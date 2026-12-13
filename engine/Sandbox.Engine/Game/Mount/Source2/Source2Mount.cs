namespace Sandbox.Mounting;

/// <summary>Mount compiled model, animation, sound and surface assets from a Source 2 game's Steam installation.</summary>
[Expose]
public abstract partial class Source2Mount : BaseGameMount
{
	/// <inheritdoc/>
	public abstract override long? SteamAppId { get; }

	/// <summary>
	/// A directory VPK (e.g. game/hlvr/pak01_dir.vpk) or a loose s&amp;box assets folder,
	/// relative to the game's installation. Loose games can reference shared s&amp;box materials and textures.
	/// </summary>
	protected abstract string ContentPath { get; }

	/// <summary>Optional VPKs to search after the main archive, in priority order. Missing archives are skipped.</summary>
	protected virtual string[] DependencyArchives => ["game/core/pak01_dir.vpk"];

	/// <summary>Map an authored shader to the shader used by this game.</summary>
	protected virtual string ResolveShader( string shader ) => shader;

	/// <summary>Adjust textures and features after import. The shader name is the original one from the material.</summary>
	protected virtual void ConfigureMaterial( Material material, string shader ) { }

	/// <summary>Alternate paths within this mount, in order, for a material missing from a model.</summary>
	protected virtual string[] GetMaterialFallbacks( string modelPath, string path ) => [];

	ResourceLoader FindResource( string path ) => GetByPath( $"mount://{Ident}/{path}" );

	string FindDependency( string path, ResourceType type )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		var entry = FindResource( path.Replace( '\\', '/' ).TrimStart( '/' ) );
		if ( entry is not null ) return entry.Type == type ? entry.Path : null;
		return content?.IsLoose == true && type is ResourceType.Material or ResourceType.Texture ? path : null;
	}

	string FindMaterial( string modelPath, string path )
	{
		if ( FindDependency( path, ResourceType.Material ) is { } original ) return original;
		foreach ( var fallback in GetMaterialFallbacks( modelPath, path ) )
			if ( FindDependency( fallback, ResourceType.Material ) is { } material ) return material;

		return null;
	}

	BaseFileSystem files;
	Content content;

	protected sealed override void Initialize( InitializeContext context )
	{
		files = SteamAppId is long appId ? context.GetFileSystem( appId ) : null;
		IsInstalled = files is not null && (files.FileExists( ContentPath ) || files.DirectoryExists( ContentPath ));
	}

	protected sealed override Task Mount( MountContext context )
	{
		content = new Content( this );
		content.Index( context, ContentPath, DependencyArchives );
		IsMounted = true;
		return Task.CompletedTask;
	}

	protected sealed override void Shutdown()
	{
		content?.Dispose();
		content = null;
	}
}
