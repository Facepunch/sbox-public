using Sandbox.Animation;

namespace Sandbox.Mounting;

// Keep existing mount packages loadable while the implementation moves to sbox-mounts.
[Expose]
[Obsolete( "Source 2 mounting has moved to sbox-mounts. This mount is inactive. Derive from BaseGameMount instead." )]
public abstract class Source2Mount : BaseGameMount
{
	public abstract override long? SteamAppId { get; }
	protected abstract string ContentPath { get; }
	protected virtual string[] DependencyArchives => [];

	protected internal virtual string ResolveShader( string shader ) => shader;
	protected internal virtual void ConfigureMaterial( Material material, string shader ) { }
	protected internal virtual string[] GetMaterialFallbacks( string modelPath, string path ) => [];
	protected internal virtual bool IncludeMap( string name ) => false;
	protected internal virtual string GetMapDependencyArchive( string name, string worldFolder ) => null;
	protected internal virtual Material CreatePostProcessMaterial( string name, IReadOnlyDictionary<string, object> profile ) => null;
	protected internal virtual void CreateMapEntities( GameObject world, IReadOnlyList<MapLoader.ObjectEntry> entities ) { }

	protected sealed override void Initialize( InitializeContext context ) { }
	protected sealed override Task Mount( MountContext context ) => Task.CompletedTask;
	protected sealed override void Shutdown() { }
}

[Expose]
[Obsolete( "Mounted animation events are now defined by the mount. This event is no longer emitted." )]
public sealed class ClipEvent : AnimationEvent
{
	public string Name { get; init; }
	public string Options { get; init; }
	public IReadOnlyDictionary<string, object> Fields { get; init; }
}
