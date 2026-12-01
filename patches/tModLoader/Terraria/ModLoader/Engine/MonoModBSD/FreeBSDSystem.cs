// From MonoMod/MonoMod#373 (Platforms/Systems/FreeBSDSystem.cs)
#nullable enable
using MonoMod.Core.Platforms;
using MonoMod.Core.Platforms.Memory;
using MonoMod.Core.Utils;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Terraria.ModLoader.Engine.MonoModBSD
{
    internal sealed class FreeBSDSystem : ISystem, IInitialize<IArchitecture>
    {
        public OSKind Target => OSKind.BSD;

        public SystemFeature Features => SystemFeature.RWXPages | SystemFeature.RXPages;

        private readonly Abi defaultAbi;
        public Abi? DefaultAbi => defaultAbi;

        private readonly nint pageSize;
        private readonly IMemoryAllocator allocator;
        public IMemoryAllocator MemoryAllocator => allocator;

        private readonly int probeReadFd;
        private readonly int probeWriteFd;

        public unsafe FreeBSDSystem()
        {
            if (PlatformDetection.Architecture is not ArchitectureKind.x86_64)
                throw new PlatformNotSupportedException("Only x86_64 is supported on FreeBSD");

            pageSize = (nint)Unix.Sysconf(FreeBSD.ScPageSize);
            allocator = new CompatPagedMemoryAllocator(new PageAllocator((uint)pageSize));

            var fds = stackalloc int[2];
            if (Unix.Pipe2(fds, Unix.PipeFlags.CloseOnExec) == -1)
                throw new Win32Exception(Unix.Errno);
            probeReadFd = fds[0];
            probeWriteFd = fds[1];

            defaultAbi = new Abi(
                new[] { SpecialArgumentKind.ReturnBuffer, SpecialArgumentKind.ThisPointer, SpecialArgumentKind.UserArguments },
                MonoModCompat.ClassifyAMD64,
                true
            );
        }

        // procfs is usually not mounted, so ask the runtime linker instead
        public unsafe IEnumerable<string?> EnumerateLoadedModuleFiles()
        {
            var modules = new List<string?>();

            FreeBSD.DlIteratePhdrCallback callback = (info, size, data) =>
            {
                modules.Add(Marshal.PtrToStringUTF8(info->Name));
                return 0;
            };

            _ = FreeBSD.DlIteratePhdr(Marshal.GetFunctionPointerForDelegate((Delegate)callback), IntPtr.Zero);
            GC.KeepAlive(callback);

            return modules;
        }

        // Probes with a pipe like LinuxSystem does. Reading the whole memory map takes
        // tens of milliseconds, and this runs for every thunk of every detoured method.
        public nint GetSizeOfReadableMemory(IntPtr start, nint guess)
        {
            var page = start & ~(pageSize - 1);
            if (!PageReadable(page))
                return 0;

            page += pageSize;
            var known = page - start;
            while (known < guess && PageReadable(page))
            {
                known += pageSize;
                page += pageSize;
            }

            return known;
        }

        // write(2) fails with EFAULT if the source is not readable
        private unsafe bool PageReadable(nint page)
        {
            if (Unix.Write(probeWriteFd, page, 1) == -1)
            {
                var error = Unix.Errno;
                if (error == 14) // EFAULT
                    return false;

                throw new Win32Exception(error);
            }

            byte discard;
            if (Unix.Read(probeReadFd, (IntPtr)(&discard), 1) == -1)
                throw new Win32Exception(Unix.Errno);

            return true;
        }

        // Returns the index of the first region ending above the address, or the length if there is none.
        // The regions are sorted and do not overlap. The man pages don't promise this, but
        // the vm_map is ordered by address:
        // https://github.com/freebsd/freebsd-src/blob/96841ea08dcfa84b954a32dc5ae1a26c28966cf4/sys/vm/vm_map.h#L180-L182
        // and the sysctl walks it in that order:
        // https://github.com/freebsd/freebsd-src/blob/96841ea08dcfa84b954a32dc5ae1a26c28966cf4/sys/kern/kern_proc.c#L2651
        private static int FindRegion(FreeBSD.VmRegion[] vmmap, nint address)
        {
            var low = 0;
            var high = vmmap.Length;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (vmmap[mid].End <= address)
                    low = mid + 1;
                else
                    high = mid;
            }

            return low;
        }

        public unsafe void PatchData(PatchTargetKind patchKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
        {
            var prot = Unix.Protection.Read | Unix.Protection.Write;
            if (patchKind == PatchTargetKind.Executable)
            {
                prot |= Unix.Protection.Execute;
            }
            Protect(patchTarget, data.Length, prot);

            var target = new Span<byte>((void*)patchTarget, data.Length);
            _ = target.TryCopyTo(backup);
            data.CopyTo(target);
        }

        private void Protect(nint addr, nint size, Unix.Protection prot)
        {
            var start = addr & ~(pageSize - 1);
            if (Unix.Mprotect(start, (nuint)(size + (addr - start)), prot) != 0)
            {
                throw new Win32Exception(Unix.Errno);
            }
        }

        private sealed class PageAllocator : QueryingMemoryPageAllocatorBase
        {
            public override uint PageSize { get; }

            public PageAllocator(uint pageSize)
            {
                PageSize = pageSize;
            }

            public override bool TryQueryPage(IntPtr pageAddr, out bool isFree, out IntPtr allocBase, out nint allocSize)
            {
                var vmmap = FreeBSD.GetVmMap();
                if (vmmap is null)
                {
                    isFree = false;
                    allocBase = IntPtr.Zero;
                    allocSize = 0;
                    return false;
                }

                nint address = pageAddr;
                var index = FindRegion(vmmap, address);
                if (index < vmmap.Length && vmmap[index].Start <= address)
                {
                    isFree = false;
                    allocBase = vmmap[index].Start;
                    allocSize = vmmap[index].End - vmmap[index].Start;
                    return true;
                }

                // free space spans from the end of the prior region to the start of the next one
                var freeStart = index > 0 ? vmmap[index - 1].End : 0;
                var freeEnd = index < vmmap.Length ? vmmap[index].Start : (nint)(IntPtr.Size == 8 ? long.MaxValue : int.MaxValue);
                isFree = true;
                allocBase = freeStart;
                allocSize = freeEnd - freeStart;
                return true;
            }

            public override bool TryAllocatePage(nint size, bool executable, out IntPtr allocated)
                => TryMap(IntPtr.Zero, size, executable, FreeBSD.MapAnon, out allocated);

            public override bool TryAllocatePage(IntPtr pageAddr, nint size, bool executable, out IntPtr allocated)
                => TryMap(pageAddr, size, executable, FreeBSD.MapAnon | FreeBSD.MapFixedExcl, out allocated);

            private static bool TryMap(IntPtr addr, nint size, bool executable, Unix.MmapFlags flags, out IntPtr allocated)
            {
                var prot = Unix.Protection.Read | Unix.Protection.Write;
                if (executable)
                    prot |= Unix.Protection.Execute;

                allocated = FreeBSD.Mmap(addr, (nuint)size, prot, Unix.MmapFlags.Private | flags, -1, 0);
                if (allocated != (IntPtr)(-1))
                    return true;

                allocated = IntPtr.Zero;
                return false;
            }

            public override bool TryFreePage(IntPtr pageAddr, [NotNullWhen(false)] out string? errorMsg)
            {
                if (Unix.Munmap(pageAddr, PageSize) != 0)
                {
                    errorMsg = new Win32Exception(Unix.Errno).Message;
                    return false;
                }

                errorMsg = null;
                return true;
            }
        }

        private IArchitecture? arch;
        void IInitialize<IArchitecture>.Initialize(IArchitecture value)
        {
            arch = value;
        }

        private readonly object nehInitLock = new();
        private INativeExceptionHelper? lazyNativeExceptionHelper;
        public INativeExceptionHelper? NativeExceptionHelper
        {
            get
            {
                lock (nehInitLock)
                    return lazyNativeExceptionHelper ??= MonoModCompat.CreateExceptionHelper(arch!);
            }
        }

        public IntPtr GetNativeJitHookConfig(int runtimeMajMin)
        {
            throw new NotImplementedException();
        }
    }
}
