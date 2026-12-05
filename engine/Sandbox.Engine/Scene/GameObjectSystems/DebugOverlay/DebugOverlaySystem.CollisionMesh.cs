using System.Runtime.InteropServices;

namespace Sandbox;

public partial class DebugOverlaySystem
{
	readonly MeshDrawList _updateMeshes = new();
	readonly MeshDrawList _fixedMeshes = new();
	Material CollisionWireMaterial => field ??= Material.Load( "materials/tools/show_collision_geometry_wire.vmat" );

	internal void DrawCollisionMesh( ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> indices, bool triangles, Color color, Transform transform )
	{
		if ( positions.IsEmpty || indices.IsEmpty || !Graphics.IsAvailable ) return;

		var draw = (inFixedUpdate ? _fixedMeshes : _updateMeshes).Next();
		var type = triangles ? Graphics.PrimitiveType.Triangles : Graphics.PrimitiveType.Lines;
		if ( !draw.Object.IsValid() || draw.Type != type || !indices.SequenceEqual( draw.Indices )
			|| !MemoryMarshal.AsBytes( positions ).SequenceEqual( MemoryMarshal.AsBytes( draw.Positions.AsSpan() ) ) )
		{
			draw.Object?.Delete();
			draw.Positions = positions.ToArray();
			draw.Indices = indices.ToArray();
			draw.Type = type;
			using var storage = new PooledSpan<WireVertex>( positions.Length );
			var vertices = storage.Span;
			var bounds = new BBox( positions[0], positions[0] );
			for ( int i = 0; i < positions.Length; ++i )
			{
				vertices[i] = new WireVertex { Position = positions[i], Color = Color32.White };
				bounds = bounds.AddPoint( positions[i] );
			}
			draw.Object = SceneMeshObject.Create( Scene.SceneWorld, CollisionWireMaterial, type, vertices, draw.Indices, bounds );
			draw.Object.RenderLayer = SceneRenderLayer.OverlayWithDepth;
			draw.Object.Flags.CastShadows = false;
			draw.Object.Flags.IncludeInCubemap = false;
			draw.Object.Tags.Add( "debugoverlay" );
		}

		draw.Object.Transform = transform;
		draw.Object.Attributes.Set( "Color", color.ToLinear() );
		draw.Object.RenderingEnabled = true;
	}

	struct WireVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Color] public Color32 Color;
	}

	sealed class MeshDraw
	{
		public SceneMeshObject Object;
		public Graphics.PrimitiveType Type;
		public Vector3[] Positions;
		public int[] Indices;
	}

	// Reuse draws in submission order. Geometry is compared by value, so edits and reordered shapes
	// work without retaining native pointers or requiring a shape registration protocol.
	sealed class MeshDrawList
	{
		readonly List<MeshDraw> _draws = [];
		int _used;

		public MeshDraw Next()
		{
			if ( _used == _draws.Count ) _draws.Add( new() );
			return _draws[_used++];
		}

		public void Reset( bool dispose = false )
		{
			if ( dispose ) _used = 0;
			for ( int i = _used; i < _draws.Count; i++ )
				_draws[i].Object?.Delete();
			_draws.RemoveRange( _used, _draws.Count - _used );
			foreach ( var draw in _draws )
			{
				if ( draw.Object.IsValid() ) draw.Object.RenderingEnabled = false;
			}
			_used = 0;
		}
	}
}
