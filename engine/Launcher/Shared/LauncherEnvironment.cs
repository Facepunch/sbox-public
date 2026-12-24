using System;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Sandbox;

public static class LauncherEnvironment
{
	/// <summary>
	/// The folder containing sbox.exe
	/// </summary>
	public static string GamePath { get; set; }

	/// <summary>
	/// The folder containing Sandbox.Engine.dll
	/// </summary>
	public static string ManagedDllPath { get; set; }

	/// <summary>
	/// ReadyToRun images of some of <see cref="ManagedDllPath"/>'s assemblies, compiled for this platform. Loaded in
	/// place of the IL when they match it. bin/managed ships to every platform, so they can't replace the IL there.
	/// </summary>
	public static string ReadyToRunDllPath { get; set; }

	public static string PlatformName
	{
		get
		{
			var platform = OperatingSystem.IsWindows() ? "win"
				: OperatingSystem.IsLinux() ? "linuxsteamrt"
				: OperatingSystem.IsMacOS() ? "osx"
				: throw new Exception( "Unsupported platform" );

			var architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "64";
			return $"{platform}{architecture}";
		}
	}

	/// <summary>
	/// On macOS, become the copy of this executable in its app bundle (game/sbox-dev.app, which the build makes beside
	/// game/sbox-dev) if there is one and this isn't it: Game Mode only engages for the executable of a bundle in the games
	/// category. Same process, same arguments. Not under a debugger, which would lose the process.
	/// </summary>
	public static void RelaunchInAppBundle()
	{
		if ( !OperatingSystem.IsMacOS() || System.Diagnostics.Debugger.IsAttached ) return;

		var executable = Environment.ProcessPath;
		if ( executable is null || executable.Contains( ".app/Contents/MacOS/", StringComparison.Ordinal ) ) return;

		var name = System.IO.Path.GetFileName( executable );
		var bundled = System.IO.Path.Combine( System.IO.Path.GetDirectoryName( executable ), $"{name}.app", "Contents", "MacOS", name );
		if ( !System.IO.File.Exists( bundled ) ) return;

		// execv wants argv null terminated: the last element stays null
		var args = Environment.GetCommandLineArgs();
		var argv = new string[args.Length + 1];
		argv[0] = bundled;
		Array.Copy( args, 1, argv, 1, args.Length - 1 );
		execv( bundled, argv );

		// Only returns if it failed: carry on as this one
	}

	[DllImport( "libc", SetLastError = true )]
	static extern int execv( string path, string[] argv );

	public static void Init()
	{
		if ( System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported )
			AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;

		GamePath = System.IO.Path.TrimEndingDirectorySeparator( AppContext.BaseDirectory );

		// this exe is in a folder inside bin - bin/win64, bin/managed
		if ( System.IO.Path.GetFileName( System.IO.Path.GetDirectoryName( GamePath ) ) == "bin" )
		{
			// go up two folders
			GamePath = System.IO.Path.GetDirectoryName( GamePath );
			GamePath = System.IO.Path.GetDirectoryName( GamePath );
		}

		// this exe is in the game folder
		ManagedDllPath = $"{GamePath}/bin/managed/";
		ReadyToRunDllPath = $"{GamePath}/bin/{PlatformName}/managed/";
		var nativeDllPath = $"{GamePath}/bin/{PlatformName}/";

		// make the game dir our current dir
		Environment.CurrentDirectory = GamePath;

		System.Environment.SetEnvironmentVariable( "FACEPUNCH_ENGINE", GamePath );

		UpdateNativeDllPath( nativeDllPath );

		// Don't update the user-level FACEPUNCH_ENGINE env var if we're running an exported standalone game!
		// EnvironmentVariableTarget.User is Windows-registry-only (a no-op on Linux/macOS).
#if !SBOX_STANDALONE
		if ( OperatingSystem.IsWindows() )
			_ = UpdateEnginePathAsync( GamePath );
#endif
	}

	/// <summary>
	/// Allows unit tests and csproj to find the engine path.
	/// </summary>
	private static async Task UpdateEnginePathAsync( string gamePath )
	{
		try
		{
			await Task.Run( () =>
			{
				if ( System.Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.User ) != gamePath )
				{
					System.Environment.SetEnvironmentVariable( "FACEPUNCH_ENGINE", gamePath, EnvironmentVariableTarget.User );
				}
			} ).ConfigureAwait( false );
		}
		catch ( Exception e )
		{
			Console.Error.WriteLine( $"Failed to update FACEPUNCH_ENGINE: {e}" );
		}
	}

	private static void UpdateNativeDllPath( string nativeDllPath )
	{
		// Keep this after assembly resolution is installed: the shared runtime is not beside the executable.
#if SBOX_DESKTOP
		NativeLibraryPaths.Current = nativeDllPath;
#else
		NetCore.NativeDllPath = nativeDllPath;
#endif

		//
		// Put our native dll path first so that when looking up native dlls we'll
		// always use the ones from our folder first
		//
		if ( OperatingSystem.IsWindows() )
		{
			var path = System.Environment.GetEnvironmentVariable( "PATH" );
			path = $"{nativeDllPath};{path}";
			System.Environment.SetEnvironmentVariable( "PATH", path );
		}
	}

	private static Assembly CurrentDomain_AssemblyResolve( object sender, ResolveEventArgs args )
	{
		// dlls with resources inside appear as a different name
		var file = $"{args.Name.Split( ',' )[0]}.dll".Replace( ".resources.dll", ".dll" );

		var il = InFolder( ManagedDllPath, file );
		if ( il is null || !System.IO.File.Exists( il ) )
			return null;

		var image = InFolder( ReadyToRunDllPath, file );
		if ( image is not null && System.IO.File.Exists( image ) && ModuleVersionId( image ) == ModuleVersionId( il ) )
			return Assembly.LoadFrom( image );

		return Assembly.LoadFrom( il );
	}

	/// <summary>
	/// The full path of <paramref name="file"/> in <paramref name="folder"/>, or null if that's outside it.
	/// Assembly names can come from untrusted code archives, never load from outside our folders.
	/// </summary>
	private static string InFolder( string folder, string file )
	{
		if ( string.IsNullOrEmpty( folder ) )
			return null;

		var path = System.IO.Path.GetFullPath( $"{folder}/{file}" );
		var root = System.IO.Path.TrimEndingDirectorySeparator( System.IO.Path.GetFullPath( folder ) ) + System.IO.Path.DirectorySeparatorChar;
		return path.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ? path : null;
	}

	/// <summary>
	/// A ReadyToRun image keeps its IL's module version id, so a different one is an image of an older build.
	/// </summary>
	private static Guid ModuleVersionId( string path )
	{
		using var pe = new PEReader( System.IO.File.OpenRead( path ) );
		var metadata = pe.GetMetadataReader();
		return metadata.GetGuid( metadata.GetModuleDefinition().Mvid );
	}
}
