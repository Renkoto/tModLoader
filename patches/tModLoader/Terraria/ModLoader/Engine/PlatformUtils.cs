using System.Runtime.InteropServices;

namespace Terraria.ModLoader.Engine;

internal static class PlatformUtils
{
	private static readonly OSPlatform NetBSD = OSPlatform.Create("NetBSD");
	private static readonly OSPlatform OpenBSD = OSPlatform.Create("OpenBSD");

	public static bool IsFreeBSD => RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD);
	public static bool IsNetBSD => RuntimeInformation.IsOSPlatform(NetBSD);
	public static bool IsOpenBSD => RuntimeInformation.IsOSPlatform(OpenBSD);

	/// <summary>
	/// FreeBSD, NetBSD and OpenBSD. These share the Unix code paths but have no
	/// native Steam API, so Steam support is disabled on them.
	/// </summary>
	public static bool IsBSD => IsFreeBSD || IsNetBSD || IsOpenBSD;
}
