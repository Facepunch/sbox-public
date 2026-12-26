using System;
using System.IO;

namespace Editor;

partial class StandaloneExporter
{
	private bool IsWindowsTarget => _exportConfig.Platform == ExportPlatform.Windows;

	/// <summary>
	/// The target's folder of native libraries in bin.
	/// </summary>
	private string PlatformFolder => IsWindowsTarget ? "win64" : "linuxsteamrt64";

	private bool IsHostTarget => IsWindowsTarget ? OperatingSystem.IsWindows() : OperatingSystem.IsLinux();

	private string ExecutableFileName => IsWindowsTarget ? $"{_exportConfig.ExecutableName}.exe" : _exportConfig.ExecutableName;

	/// <summary>
	/// The target's .NET runtime: the engine's own for the platform it runs on, else the one fetched for exporting.
	/// </summary>
	private string RuntimeDirectory( string engineDir ) => IsHostTarget
		? Path.Combine( engineDir, "bin", "dotnet" )
		: Path.Combine( engineDir, "bin", "export", PlatformFolder, "dotnet" );

	private string MissingPlatformHint => IsHostTarget
		? "build the engine"
		: $"fetch the {_exportConfig.Platform} files with: dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- export-platform {PlatformFolder}";

	/// <summary>
	/// Fails before anything is compiled or copied when the engine lacks the target's files.
	/// </summary>
	private void ValidatePlatformFiles()
	{
		var engineDir = Environment.CurrentDirectory;
		var required = new[]
		{
			LauncherTemplate( engineDir ),
			Path.Combine( engineDir, "bin", PlatformFolder, IsWindowsTarget ? "engine2.dll" : "libengine2.so" ),
			Path.Combine( RuntimeDirectory( engineDir ), "shared" ),
		};

		var missing = required.Where( x => !File.Exists( x ) && !Directory.Exists( x ) ).ToList();
		if ( missing.Count > 0 )
			throw new FileNotFoundException( $"Can't export for {_exportConfig.Platform}, {MissingPlatformHint}. Missing: {string.Join( ", ", missing )}" );
	}

	/// <summary>
	/// The target's apphost: the engine's own build for the platform it runs on, else the one fetched for exporting.
	/// </summary>
	private string LauncherTemplate( string engineDir )
	{
		var name = IsWindowsTarget ? LauncherName + ".exe" : LauncherName;
		return IsHostTarget
			? Path.Combine( engineDir, "bin", "managed", name )
			: Path.Combine( engineDir, "bin", "export", PlatformFolder, name );
	}
}
