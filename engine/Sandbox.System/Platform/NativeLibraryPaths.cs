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
		=> System.IO.Path.Combine( AppContext.BaseDirectory, OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName );
}
