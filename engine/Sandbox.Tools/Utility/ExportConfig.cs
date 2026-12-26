using System;

namespace Editor;

/// <summary>
/// The platform an exported game runs on.
/// </summary>
public enum ExportPlatform
{
	Windows,
	Linux
}

public class ExportConfig
{
	public Project Project { get; set; }

	/// <summary>
	/// Assemblies can reference asset packages. This is a list
	/// of packages that the compiled code references.
	/// </summary>
	public HashSet<string> CodePackages = new();

	/// <summary>
	/// If the compile process created any assemblies
	/// </summary>
	public Dictionary<string, object> AssemblyFiles { get; set; }

	/// <summary>
	/// Where are we putting the exported build?
	/// </summary>
	[Title( "Export Directory" ), Editor( "folder" )]
	public string TargetDir { get; set; }

	/// <summary>
	/// The platform to export for. Exporting for one other than the editor's needs its files first:
	/// <c>SboxBuild export-platform</c>.
	/// </summary>
	[Title( "Platform" )]
	public ExportPlatform Platform { get; set; } = ExportPlatform.Windows;

	/// <summary>
	/// The executable's name for this export, without extension
	/// </summary>
	[Title( "Executable Name" )]
	public string ExecutableName { get; set; }

	/// <summary>
	/// The icon for the target .exe
	/// </summary>
	[Title( "Executable Icon" )] // can't make this a .ico picker yet, we should really just convert from png ourselves though
	public string TargetIcon { get; set; }

	/// <summary>
	/// The image shown while the game starts and loads: a PNG or JPG file, or a texture. A 1920x1080 image fills a 16:9 window.
	/// </summary>
	[Title( "Startup Image" )]
	public string StartupImage { get; set; }

	/// <summary>
	/// The Steam AppID for the target .exe
	/// </summary>
	[Title( "Steam App ID" )]
	public uint AppId { get; set; }

	/// <summary>
	/// Game's build date
	/// </summary>
	public DateTime BuildDate { get; set; } = DateTime.Now;
}
