using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Sandbox;

/// <summary>A project file and its launcher preferences, without compilation or engine state.</summary>
public sealed class ProjectDocument
{
	[JsonPropertyName( "Path" )]
	public string ConfigFilePath { get; }
	public bool Active { get; set; }
	public bool Pinned { get; set; }
	public DateTimeOffset LastOpened { get; set; }
	[JsonIgnore] public bool Broken { get; private set; }
	[JsonIgnore] public DirectoryInfo RootDirectory { get; }
	[JsonIgnore] public DataModel.ProjectConfig Config { get; private set; }
	[JsonIgnore] public bool IsBuiltIn => Config?.Type is "tool" or "menu";
	[JsonIgnore] public string ViewUrl => $"https://sbox.game/{Config.FullIdent.Replace( ".", "/" )}/";

	[JsonConstructor]
	public ProjectDocument( string configFilePath )
	{
		try
		{
			ConfigFilePath = NormalizeConfigFilePath( configFilePath );
			if ( ConfigFilePath is not null ) RootDirectory = new DirectoryInfo( Path.GetDirectoryName( ConfigFilePath ) );
		}
		catch ( Exception ) { Broken = true; }
	}

	public static string NormalizeConfigFilePath( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;
		if ( !path.EndsWith( ".sbproj", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal ) )
			path = Path.Combine( path, ".sbproj" );
		return Path.GetFullPath( path );
	}

	public static DataModel.ProjectConfig ReadConfig( string path, string json = null )
	{
		var config = JsonSerializer.Deserialize( json ?? File.ReadAllText( path ), ProjectDataJson.Default.ProjectConfig );
		config.Init( path );
		return config;
	}

	public bool LoadMinimal()
	{
		try
		{
			Config = ReadConfig( ConfigFilePath );
			Broken = false;
			return true;
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Could not read project {ConfigFilePath}" );
			Broken = true;
			Active = false;
			return false;
		}
	}

	public void Save()
	{
		if ( Config is null || Broken ) return;
		File.WriteAllText( ConfigFilePath, Config.ToJson() );
	}

	public string GetRootPath() => RootDirectory.FullName;
	public string GetAssetsPath()
	{
		var files = new LocalFileSystem( RootDirectory.FullName );
		try { return files.GetFullPath( "Assets" ); }
		finally { files.Dispose(); }
	}
}
