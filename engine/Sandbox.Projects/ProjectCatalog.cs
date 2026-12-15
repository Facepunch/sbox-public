using System.IO;
using System.Text.Json;

namespace Sandbox;

/// <summary>The saved list of project files. Does not register, mount or compile projects.</summary>
public sealed class ProjectCatalog
{
	static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	readonly BaseFileSystem config;
	List<ProjectDocument> projects = [];

	public ProjectCatalog( BaseFileSystem config )
	{
		ArgumentNullException.ThrowIfNull( config );
		this.config = config;
		Refresh();
	}

	public IEnumerable<ProjectDocument> GetAll() => projects;
	public bool Remove( ProjectDocument project ) => projects.Remove( project );

	public void Refresh()
	{
		try
		{
			projects = config.FileExists( "/addons.json" )
				? JsonSerializer.Deserialize( config.ReadAllText( "/addons.json" ), ProjectDataJson.Default.ListProjectDocument ) ?? [] : [];
		}
		catch ( Exception error ) when ( error is JsonException or IOException or UnauthorizedAccessException )
		{
			// A partial write or unavailable file must not prevent opening a project. Only SaveList writes it back.
			Log.Warning( error, "Could not read the saved project catalog" );
			projects = [];
		}

		foreach ( var project in projects ) project?.LoadMinimal();
		projects = projects.Where( p => p is not null && !p.Broken ).DistinctBy( p => p.ConfigFilePath, PathComparer ).ToList();
	}

	public void SaveList() => config.WriteAllText( "/addons.json", JsonSerializer.Serialize( projects, ProjectDataJson.Default.ListProjectDocument ) );

	public ProjectDocument TryAddFromFile( string path )
	{
		var normalized = ProjectDocument.NormalizeConfigFilePath( path );
		var existing = projects.FirstOrDefault( p => PathComparer.Equals( p.ConfigFilePath, normalized ) );
		if ( existing is not null ) return existing;
		var project = new ProjectDocument( normalized ) { LastOpened = DateTime.Now - TimeSpan.FromSeconds( 10 ) };
		if ( !project.LoadMinimal() ) return null;
		if ( project.Config.Upgrade() ) project.Save();
		projects.Add( project );
		return project;
	}
}
