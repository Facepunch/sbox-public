using System.IO;
using System.Runtime.InteropServices;

namespace Borealis.Source2.Compression;

/// <summary>
/// Loads the engine's native meshoptimizer library once for decoding, meshlet building and simplification.
/// Callers must validate inputs because the library is built without assertions.
/// </summary>
internal static class MeshoptLibrary
{
	/// <summary>The library's name as <c>DllImport</c> asks for it.</summary>
	public const string Name = "meshopt";

	static readonly object loadLock = new();
	static IntPtr handle;
	static bool tried;

	/// <summary>Where to look first for the library; the engine's native folder beside the application otherwise.</summary>
	public static string Directory { get; set; }

	/// <summary>Whether the library is there to call.</summary>
	public static bool Available => Load() != IntPtr.Zero;

	/// <summary>The library's handle, or zero when it isn't found. Looks once.</summary>
	public static IntPtr Load()
	{
		lock ( loadLock )
		{
			if ( tried ) return handle;
			tried = true;
			var file = OperatingSystem.IsWindows() ? $"{Name}.dll" : OperatingSystem.IsMacOS() ? $"lib{Name}.dylib" : $"lib{Name}.so";
			foreach ( var directory in Candidates() )
			{
				var path = Path.Combine( directory, file );
				if ( File.Exists( path ) && NativeLibrary.TryLoad( path, out handle ) ) return handle;
			}

			// The launcher puts the engine's native folder on the library search path: load by name as a last resort
			return NativeLibrary.TryLoad( file, out handle ) ? handle : handle = IntPtr.Zero;
		}
	}

	/// <summary>An export's address; throws when the library or the export isn't there.</summary>
	public static IntPtr Export( string name )
	{
		var library = Load();
		if ( library == IntPtr.Zero ) throw new DllNotFoundException( $"The engine's {Name} library wasn't found beside {AppContext.BaseDirectory}" );
		return NativeLibrary.GetExport( library, name );
	}

	static IEnumerable<string> Candidates()
	{
		if ( !string.IsNullOrEmpty( Directory ) ) yield return Directory;

		// The engine's native folder is bin/<platform> under the game root, as the launcher and NetCore use it: the install's root
		// on Steam (sbox/bin/win64), the game folder in a checkout (game/bin/win64). Then the checkout's game folder above the
		// application (the tests' output) and a platform folder beside it
		var native = OperatingSystem.IsWindows() ? "win64" : OperatingSystem.IsMacOS() ? "osxarm64" : "linuxsteamrt64";
		for ( var dir = new DirectoryInfo( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			yield return Path.Combine( dir.FullName, "bin", native );
			yield return Path.Combine( dir.FullName, native );
			yield return Path.Combine( dir.FullName, "game", "bin", native );
		}
	}
}
