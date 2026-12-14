using Borealis.Source2.Models;
using Borealis.Source2.Resources;

namespace Sandbox.Mounting.Source2;

sealed partial class WorldScene
{
	PhysicsGroupDescription ReadPhysics()
	{
		var path = $"{folder}/world_physics";
		Dictionary<string, object> data = null;
		if ( local.ReadDependency( path + ".vphys" ) is { } bytes )
			data = ResourceFile.Read( bytes ).ReadData();
		else if ( local.ReadDependency( path + ".vmdl" ) is { } model )
			new ModelFile.ImportData( physics => data = physics ).Read( model, local.ReadDependency );

		if ( data is null ) return null;
		var attributes = data.GetValueOrDefault( "m_collisionAttributes" ) as object[];
		var hashes = data.GetValueOrDefault( "m_surfacePropertyHashes" ) as object[] ?? [];
		var surfaces = hashes.Select( hash => Surface.All.Values.FirstOrDefault( s => s.NameHash == unchecked((uint)Kv.Number( hash )) ) ).ToList();
		var bodies = new Dictionary<int, PhysicsBodyBuilder>();

		// Only solids and player clips should block players. Other games bake non-solid
		// shapes for visibility, sound, navigation and other specialised queries too.
		bool IsSolid( Dictionary<string, object> shape )
		{
			var index = (int)Kv.Number( shape.GetValueOrDefault( "m_nCollisionAttributeIndex" ) );
			return attributes?.ElementAtOrDefault( index ) is not Dictionary<string, object> attr ||
				attr.GetValueOrDefault( "m_InteractAsStrings" ) is not object[] { Length: > 0 } layers ||
				layers.OfType<string>().Any( x => x.ToLowerInvariant() is "solid" or "contents_solid" or "playerclip" or "window" or "passbullets" );
		}

		PhysicsBodyBuilder Body( int slot )
		{
			if ( !bodies.TryGetValue( slot, out var body ) )
				bodies[slot] = body = new PhysicsBodyBuilder { Surface = surfaces.ElementAtOrDefault( slot ) };
			return body;
		}

		foreach ( var part in Kv.Objects( data.GetValueOrDefault( "m_parts" ) ) )
		{
			var shapes = (Dictionary<string, object>)part["m_rnShape"];
			foreach ( var kind in ShapeKinds )
			{
				foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( kind.List ) ) )
				{
					if ( !IsSolid( entry ) ) continue;
					var body = Body( (int)Kv.Number( entry.GetValueOrDefault( "m_nSurfacePropertyIndex" ) ) );
					AddShape( body, kind.Shape, (Dictionary<string, object>)entry[kind.Shape] );
				}
			}

			// Newer worlds pack shapes with the same collision rules into a compound.
			// Its material palette follows the shape IDs (sphere, capsule, hull, mesh).
			foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( "m_compounds" ) ) )
			{
				if ( !IsSolid( entry ) ) continue;
				var compound = (Dictionary<string, object>)entry["m_Compound"];
				var slots = compound.GetValueOrDefault( "m_CompoundMaterialIndices" ) as object[];
				int index = 0;
				foreach ( var kind in ShapeKinds )
				{
					foreach ( var shape in Kv.Objects( compound.GetValueOrDefault( kind.CompoundList ) ) )
						AddShape( Body( (int)Kv.Number( slots?.ElementAtOrDefault( index++ ) ) ), kind.Shape, shape );
				}
			}
		}
		return bodies.Count > 0 ? PhysicsGroupDescription.Create( $"{ResourcePrefix}/world_physics.vphys", [.. bodies.Values], surfaces ) : null;
	}

	static readonly (string List, string Shape, string CompoundList)[] ShapeKinds =
		[("m_spheres", "m_Sphere", "m_Spheres"), ("m_capsules", "m_Capsule", "m_Capsules"), ("m_hulls", "m_Hull", "m_Hulls"), ("m_meshes", "m_Mesh", "m_Meshes")];

	static void AddShape( PhysicsBodyBuilder body, string kind, Dictionary<string, object> shape )
	{
		switch ( kind )
		{
			case "m_Sphere":
				body.AddSphere( new Sphere( Kv.Vector3( shape["m_vCenter"] ), (float)Kv.Number( shape["m_flRadius"] ) ) );
				break;
			case "m_Capsule":
				var ends = (object[])shape["m_vCenter"];
				body.AddCapsule( new Capsule( Kv.Vector3( ends[0] ), Kv.Vector3( ends[1] ), (float)Kv.Number( shape["m_flRadius"] ) ) );
				break;
			case "m_Hull":
				body.AddHull( VmdlImporter.CollisionVertices( shape ) );
				break;
			case "m_Mesh":
				var materials = shape.GetValueOrDefault( "m_Materials" ) switch
				{
					byte[] indices => indices,
					object[] indices => Array.ConvertAll( indices, x => checked((byte)Kv.Number( x )) ),
					_ => Array.Empty<byte>()
				};
				body.AddMesh( VmdlImporter.CollisionVertices( shape ), VmdlImporter.CollisionTriangles( shape ), materials );
				break;
		}
	}
}
