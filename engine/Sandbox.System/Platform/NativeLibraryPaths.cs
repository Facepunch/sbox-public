namespace Sandbox;

/// <summary>Shared library search location, configured before any native imports.</summary>
internal static class NativeLibraryPaths
{
	internal static string Default => true switch
	{
		_ when OperatingSystem.IsWindows() => "bin/win64/",
		_ when OperatingSystem.IsLinux() => "bin/linuxsteamrt64/",
		_ when OperatingSystem.IsMacOS() => "bin/osxarm64/",
		_ => throw new PlatformNotSupportedException()
	};
	internal static string Current { get; set; } = Default;

	internal static string GetExecutablePath( string baseName )
	{
		var name = OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName;

		// we might be one of the executables in bin/managed ourselves
		var game = System.IO.Path.TrimEndingDirectorySeparator( AppContext.BaseDirectory );
		if ( System.IO.Path.GetFileName( System.IO.Path.GetDirectoryName( game ) ) == "bin" )
			game = System.IO.Path.GetDirectoryName( System.IO.Path.GetDirectoryName( game ) );

		var path = System.IO.Path.Combine( game, name );
		if ( System.IO.File.Exists( path ) )
			return path;

		var managed = System.IO.Path.Combine( game, "bin", "managed", name );
		return System.IO.File.Exists( managed ) ? managed : path;
	}
}
