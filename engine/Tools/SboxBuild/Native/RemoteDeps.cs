namespace Facepunch.Native;

/// <summary>
/// Dependencies downloaded from Facepunch/sbox-thirdparty during the build. To bump one,
/// run its workflow there and change Version here.
/// </summary>
public static class RemoteDeps
{
	/// <summary>
	/// Releases are tagged "name-version" with assets "name-version-platform.zip|tar.gz".
	/// </summary>
	public sealed record Dep( string Name, string Version, string Dir )
	{
		public string Tag => $"{Name}-{Version}";

		/// <summary>For a release with more than one asset per platform: this one is "name-version-platform-suffix".</summary>
		public string AssetSuffix { get; init; }

		/// <summary>For a build that needs another platform's asset: the platform in the asset's name. Null for the one being built.</summary>
		public string AssetPlatform { get; init; }

		/// <summary>What this restores, for its marker and the log: the name, and the asset's platform and suffix when it has one.</summary>
		public string Key => string.Join( "-", new[] { Name, AssetPlatform, AssetSuffix }.Where( x => x is not null ) );

		/// <summary>The release and, for a suffixed asset, which of its assets.</summary>
		public string Label => AssetSuffix is null ? Tag : $"{Tag} {AssetSuffix}";

		/// <summary>Platforms this publishes, or null for all of them.</summary>
		public string[] Platforms { get; init; }

		/// <summary>Bumped when a release is rebuilt under a tag it already had. The marker the
		/// download writes keys on the tag, so without this an in place rebuild - which is what
		/// _release.yml does, it clobbers the assets - leaves a working tree on the copy it
		/// already extracted. A clean checkout picks the new one up regardless; this is for the
		/// trees that are not clean.</summary>
		public int Rebuild { get; init; }

		/// <summary>Where the run time binaries go as well as beside the headers. More than one
		/// where a build time tool loads them from its own directory too.</summary>
		public string[] RuntimeDir { get; init; } = ["../game/bin"];

		/// <summary>Whether RuntimeDir takes executables, not just shared libraries.</summary>
		public bool RuntimeExecutables { get; init; }

		/// <summary>An archive directory already laid out as it should appear under RuntimeDir,
		/// for a release that ships more than we hand to the engine.</summary>
		public string RuntimeTree { get; init; }

		/// <summary>The archive's one top level directory, which becomes Dir exactly: Dir is emptied
		/// first and nothing is split off into lib, bin or a platform folder. The marker goes beside
		/// Dir rather than in it, so Dir holds only what the release does.</summary>
		public string ExactTree { get; init; }

		public bool SupportsPlatform( string platform ) =>
			Platforms is null || Platforms.Contains( platform, StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>The platforms that build everything. The others are console or arm only.</summary>
	private static readonly string[] DESKTOP = ["win64", "linuxsteamrt64", "osxarm64"];
	private static readonly string[] WIN = ["win64"];

	/// <summary>
	/// The engine's own build of the .NET runtime, which the launchers, the tools in game/bin/managed
	/// and the tests run on. Every build restores it, managed only builds and public distributions
	/// included, which fetch none of the other dependencies. Its framework folder is
	/// shared/Microsoft.NETCore.App/11.0.1: a release of another .NET version also changes the
	/// createdump paths in steamworks/depot.*.linuxsteamrt64.vdf.
	/// </summary>
	public static readonly Dep DotnetRuntime = new( "dotnet-runtime", "v11.0.1-p33-55685a3f", "../game/bin/dotnet" )
	{ Platforms = DESKTOP, ExactTree = "dotnet", Rebuild = 1 };

	/// <summary>
	/// The crossgen2 that runtime's build made, with its JIT. The Windows Retail build compiles its ReadyToRun images with it
	/// (ScriptRuntimeImages), so their code has the JIT's fixes. A build tool: it stays out of game/ and ships nowhere.
	/// </summary>
	public static readonly Dep DotnetCrossgen2 = DotnetRuntime with
	{ Dir = "../engine/Tools/thirdparty/crossgen2", Platforms = WIN, ExactTree = "crossgen2", AssetSuffix = "crossgen2" };

	/// <summary>
	/// That runtime's Linux build. The Windows Retail build compiles the Linux ReadyToRun images against its framework, which is
	/// the one they run on. Like the compiler, it stays out of game/.
	/// </summary>
	public static readonly Dep DotnetRuntimeLinux = DotnetRuntime with
	{ Dir = "../engine/Tools/thirdparty/dotnet-linuxsteamrt64", Platforms = WIN, AssetPlatform = "linuxsteamrt64" };

	public static readonly Dep[] All =
	[
		// schemacompiler and the other devtools link tier0, which needs SDL3 beside them.
		new( "sdl3", "release-3.4.14", "thirdparty/sdl3" )
			{ Rebuild = 2, RuntimeDir = ["../game/bin", "devtools/bin"] },
		new( "dav1d", "1.5.3", "thirdparty/dav1d" ) { Rebuild = 2 },
		new( "libcurl", "8.12.1", "thirdparty/libcurl" ) { Rebuild = 6 },
		new( "libopus", "v1.5.2", "thirdparty/libopus" ) { Rebuild = 2 },
		new( "libvpx", "v1.16.0", "thirdparty/libvpx" ) { Rebuild = 3 },
		new( "libwebp", "v1.5.0", "thirdparty/libwebp" ) { Rebuild = 2 },
		new( "libwebm", "1.0.0.32", "thirdparty/libwebm" ) { Rebuild = 2 },
		new( "libyuv", "4afb965", "thirdparty/libyuv" ) { Rebuild = 2 },
		new( "svtav1", "v4.1.0", "thirdparty/svtav1" ) { Rebuild = 2 },
		new( "slang", "v2026.24.1", "thirdparty/slang" ),
		new( "dxc", "v1.9.2607", "thirdparty/dxc" ) { Rebuild = 2 },
		new( "openexr", "v2.5.8", "thirdparty/openexr" ) { Rebuild = 2 },
		new( "alembic", "1.7.16", "thirdparty/alembic" ) { Rebuild = 2 },
		new( "lame", "3.100", "thirdparty/lame" ) { Rebuild = 2 },
		new( "oidn", "v1.4.3", "thirdparty/oidn" ) { Rebuild = 2, Platforms = DESKTOP },
		new( "embree", "v3.13.5", "thirdparty/embree" ) { Rebuild = 2, Platforms = DESKTOP },
		new( "bc7enc", "b9438627eef73a1157e84201b6fa6eb2ffd6d9f0", "thirdparty/bc7enc" ) { Platforms = DESKTOP },
		new( "ispc-texcomp", "master", "thirdparty/ispc-texcomp" ) { Rebuild = 2, Platforms = DESKTOP },
		new( "openxr-loader", "release-1.1.43", "thirdparty/openxr" ) { Rebuild = 2, Platforms = DESKTOP },
		// Qt builds far more than the editor loads. Its release names the shipped set in a
		// runtime tree, already laid out the way it lands beside the engine.
		new( "qt5", "master", "thirdparty/qt5" ) { Rebuild = 2, Platforms = DESKTOP, RuntimeTree = "runtime" },
		// The crash handler is an executable, and only Windows builds minidump.cpp.
		new( "sentry-native", "0.11.3", "thirdparty/sentry" )
			{ Platforms = WIN, RuntimeExecutables = true },
		DotnetRuntime,
		DotnetCrossgen2,
		DotnetRuntimeLinux,
	];
}
