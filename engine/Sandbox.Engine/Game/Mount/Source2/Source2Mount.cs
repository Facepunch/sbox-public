namespace Sandbox.Mounting;

/// <summary>Mount compiled map, model, animation, sound and surface resources from a Source 2 game's Steam installation.</summary>
[Expose]
public abstract class Source2Mount : BaseGameMount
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
	protected internal virtual string ResolveShader( string shader ) => shader;

	/// <summary>Adjust textures and features after import. The shader name is the original one from the material.</summary>
	protected internal virtual void ConfigureMaterial( Material material, string shader ) { }

	/// <summary>Alternate paths within this mount, in order, for a material missing from a model.</summary>
	protected internal virtual string[] GetMaterialFallbacks( string modelPath, string path ) => [];

	/// <summary>Filter top-level map archives by name, without the extension.</summary>
	protected internal virtual bool IncludeMap( string name ) => true;

	/// <summary>An optional archive of additional resources specific to this map.</summary>
	protected internal virtual string GetMapDependencyArchive( string name, string worldFolder ) => null;

	/// <summary>Build the tone mapping material for a compiled post-processing profile referenced by a map.</summary>
	protected internal virtual Material CreatePostProcessMaterial( string name, IReadOnlyDictionary<string, object> profile ) => null;

	/// <summary>Create game objects for the world's Hammer entities. Resource paths are resolved within the map.</summary>
	protected internal virtual void CreateMapEntities( GameObject world, IReadOnlyList<MapLoader.ObjectEntry> entities ) { }

	internal ResourceLoader FindResource( string path ) => GetByPath( $"mount://{Ident}/{path}" );

	internal BaseFileSystem Files { get; private set; }
	Source2.Content content;

	protected sealed override void Initialize( InitializeContext context )
	{
		Files = SteamAppId is long appId ? context.GetFileSystem( appId ) : null;
		IsInstalled = Files is not null && (Files.FileExists( ContentPath ) || Files.DirectoryExists( ContentPath ));
	}

	protected sealed override Task Mount( MountContext context )
	{
		content = new Source2.Content( this );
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
