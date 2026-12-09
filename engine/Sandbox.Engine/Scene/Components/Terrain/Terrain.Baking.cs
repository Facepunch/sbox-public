using Editor;
using Sandbox.Resources;

namespace Sandbox;

public partial class Terrain : ISceneCompile, IHasPhysicsDescription
{
	private readonly record struct CollisionBake( PhysicsGroupDescription Physics, Guid MapsId );

	[Expose, Property, Hide]
	private CollisionBake? BakedCollision;

	private PhysicsGroupDescription Physics => BakedCollision is { } bake && bake.MapsId == Storage?.MapsContentId ? bake.Physics : null;

	PhysicsGroupDescription IHasPhysicsDescription.Physics => Physics;
	void IHasPhysicsDescription.OnPhysicsReloaded() => Rebuild();

	private (int Revision, float Size, float Height) CollisionSource => (Storage.MapsRevision, Storage.TerrainSize, Storage.TerrainHeight);

	string CollisionFilename => $"terrain/{Id:N}/collision_terrain.vphys_c";

	SceneCompileWork ISceneCompile.GetWork()
	{
		return new( "Terrain collision", $"Bake collision for {GameObject.Name}",
			Active && EnableCollision && Storage is not null ? BakeCollision : null )
		{
			Outputs = [CollisionFilename],
			Clear = _ => SetBakedPhysics( null )
		};
	}

	Task BakeCollision( ICompileContext context )
	{
		context.CancellationToken.ThrowIfCancellationRequested();
		var data = SerializeCollisionForBake();
		var path = Resource.FixPath( Scene.Editor.GetSceneFolder().WriteFile( CollisionFilename, data ) );
		NativeEngine.g_pResourceSystem.ReloadResource( path );
		SetBakedPhysics( PhysicsGroupDescription.Load( path ) ?? throw new InvalidOperationException( $"Could not load '{path}'." ) );
		return Task.CompletedTask;
	}

	internal byte[] SerializeCollisionForBake()
	{
		// Another terrain may have edited and saved the same storage.
		if ( _shapeResolution != Storage.Resolution || _shapeSource != CollisionSource )
			Rebuild();

		if ( _shape?._shape is not PhysicsShape3d shape || !shape.IsValid || Storage.MapsContentId == Guid.Empty )
			throw new InvalidOperationException( $"Save the terrain and enable its collider before baking '{GameObject.Name}'." );

		return VPhysWriter.WriteHeightField( shape );
	}

	void SetBakedPhysics( PhysicsGroupDescription physics )
	{
		CollisionBake? bake = physics is null ? null : new CollisionBake( physics, Storage.MapsContentId );
		if ( BakedCollision == bake ) return;
		BakedCollision = bake;
		Scene.Editor?.MarkBakeReferencesChanged();
	}
}
