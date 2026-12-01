// Glue needed to plug the FreeBSD system into MonoMod.Core 1.3.2 from outside. Not part of upstream.
// Revert the commit which added this folder once tModLoader uses a MonoMod release with FreeBSD support.
#nullable enable
using MonoMod.Core.Platforms;
using MonoMod.Core.Platforms.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Terraria.ModLoader.Engine.MonoModBSD;

internal static class MonoModCompat
{
	[ModuleInitializer]
	internal static void Install()
	{
		if (OperatingSystem.IsFreeBSD() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
			InstallTriple();
	}

	// Kept out of Install, so that MonoMod is not loaded on other systems
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void InstallTriple()
	{
		var system = new FreeBSDSystem();
		var arch = PlatformTriple.CreateCurrentArchitecture(system);
		var runtime = PlatformTriple.CreateCurrentRuntime(system, arch);

		// PlatformTriple.SetPlatformTriple is broken in 1.3.2, it always throws
		var current = typeof(PlatformTriple).GetField("lazyCurrent", BindingFlags.NonPublic | BindingFlags.Static)!;
		current.SetValue(null, new PlatformTriple(arch, system, runtime));
	}

	public static Classifier ClassifyAMD64
		=> GetInternalMethod("MonoMod.Core.Platforms.Systems.SystemVABI", "ClassifyAMD64").CreateDelegate<Classifier>();

	public static INativeExceptionHelper CreateExceptionHelper(IArchitecture arch)
	{
		// The Linux helper also works on FreeBSD
		string path = Path.Combine(Path.GetTempPath(), $"mm-exhelper.so.{Guid.NewGuid():N}");
		using (var source = typeof(PlatformTriple).Assembly.GetManifestResourceStream("exhelper_linux_x86_64.so"))
		using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
			source!.CopyTo(file);

		var create = GetInternalMethod("MonoMod.Core.Platforms.Systems.PosixExceptionHelper", "CreateHelper");
		return (INativeExceptionHelper)create.Invoke(null, new object[] { arch, path })!;
	}

	private static MethodInfo GetInternalMethod(string type, string name)
		=> typeof(PlatformTriple).Assembly.GetType(type, true)!.GetMethod(name)!;
}

// Replaces QueryingPagedMemoryAllocator: its page search, and the one in PagedMemoryAllocator, are broken in 1.3.2.
// Pages are kept and reused instead of being unmapped.
internal sealed class CompatPagedMemoryAllocator : PagedMemoryAllocator, IMemoryAllocator
{
	private readonly QueryingMemoryPageAllocatorBase pageAlloc;
	private readonly List<Page> pages = new();

	public CompatPagedMemoryAllocator(QueryingMemoryPageAllocatorBase alloc) : base((nint)alloc.PageSize)
	{
		pageAlloc = alloc;
	}

	bool IMemoryAllocator.TryAllocate(AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
	{
		lock (pages) {
			if (TryUseExistingPage(request, 0, nint.MaxValue, out allocated))
				return true;

			return pageAlloc.TryAllocatePage(PageSize, request.Executable, out IntPtr address) && TryUseNewPage(address, request, out allocated);
		}
	}

	bool IMemoryAllocator.TryAllocateInRange(PositionedAllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
	{
		nint lowBound = RoundDownToPageBoundary(request.LowBound + PageSize - 1);
		nint highBound = RoundDownToPageBoundary(request.HighBound);
		nint target = request.Target;
		nint low = RoundDownToPageBoundary(target);
		nint high = low + PageSize;

		lock (pages) {
			if (TryUseExistingPage(request.Base, lowBound, highBound, out allocated))
				return true;

			// search outwards from the target for free space, closest side first
			while (low >= lowBound || high < highBound) {
				bool goingUp = high < highBound && (low < lowBound || target - low >= high - target);
				if (TryAllocateAt(request.Base, ref goingUp ? ref high : ref low, goingUp, out allocated))
					return true;
			}

			return false;
		}
	}

	private bool TryUseExistingPage(AllocationRequest request, nint lowBound, nint highBound, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
	{
		foreach (var page in pages) {
			if (page.IsExecutable == request.Executable && page.BaseAddr >= lowBound && page.BaseAddr < highBound
				&& page.TryAllocate((uint)request.Size, (uint)request.Alignment, out var allocation)) {
				allocated = allocation;
				return true;
			}
		}

		allocated = null;
		return false;
	}

	private bool TryAllocateAt(AllocationRequest request, ref nint page, bool goingUp, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
	{
		allocated = null;
		if (!pageAlloc.TryQueryPage(page, out bool isFree, out IntPtr baseAddr, out nint allocSize)) {
			page += goingUp ? PageSize : -PageSize;
			return false;
		}

		if (isFree && pageAlloc.TryAllocatePage(page, PageSize, request.Executable, out IntPtr address) && TryUseNewPage(address, request, out allocated))
			return true;

		page = goingUp ? baseAddr + allocSize : baseAddr - PageSize;
		return false;
	}

	private bool TryUseNewPage(IntPtr address, AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
	{
		var page = new Page(this, address, (uint)PageSize, request.Executable);
		pages.Add(page);

		bool success = page.TryAllocate((uint)request.Size, (uint)request.Alignment, out var allocation);
		allocated = allocation;
		return success;
	}

	// never called, as both entry points are replaced above
	protected override bool TryAllocateNewPage(AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
		=> throw new NotSupportedException();

	protected override bool TryAllocateNewPage(PositionedAllocationRequest request, nint targetPage, nint lowPageBound, nint highPageBound, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
		=> throw new NotSupportedException();

	// called for empty pages, which stay mapped
	protected override bool TryFreePage(Page page, [NotNullWhen(false)] out string? errorMsg)
	{
		errorMsg = null;
		return true;
	}
}
