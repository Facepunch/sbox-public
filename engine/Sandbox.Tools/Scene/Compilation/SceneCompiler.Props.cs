using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;
using Sandbox.Rendering;

namespace Editor;

partial class SceneCompiler
{
	/// <summary>
	/// The props a scene has more than one of, whose geometry is read once and stays in the prop's own space for the
	/// copies to share.
	/// </summary>
	sealed class PropCopies
	{
		readonly HashSet<(Model, ulong, int, Vector3)> repeated;
		readonly Dictionary<(Vertex[], Vector3), (CompiledVertex[] Vertices, BBox Bounds)> geometry = [];

		public PropCopies( IEnumerable<ModelRenderer> props )
		{
			repeated = props.GroupBy( Key ).Where( x => x.Skip( 1 ).Any() ).Select( x => x.Key ).ToHashSet();
		}

		// A lightmapped prop is unwrapped for its scale, any other only has it in its vertices when it's stretched
		static (Model, ulong, int, Vector3) Key( ModelRenderer prop ) => (prop.Model, prop.BodyGroups, prop.LightmapLod,
			prop.Lightmap is null && IsEven( prop.WorldScale ) ? Vector3.One : prop.WorldScale);

		public bool Contains( ModelRenderer prop ) => repeated.Contains( Key( prop ) );

		/// <summary>
		/// A draw's vertices for the copies to share, stretched by <paramref name="scale"/>. <see cref="LightmapGeometry"/>
		/// gives each copy the same draws, so its arrays tell them apart.
		/// </summary>
		public (CompiledVertex[] Vertices, BBox Bounds) Read( LightmapGeometry.Draw draw, Vector3 scale )
		{
			if ( !geometry.TryGetValue( (draw.Vertices, scale), out var shared ) )
			{
				var vertices = Compiled( draw, new GeometryTransform( new Transform( Vector3.Zero, Rotation.Identity, scale ) ), Vector2.Zero );
				geometry[(draw.Vertices, scale)] = shared = (vertices, SceneCompiler.Bounds( vertices ));
			}

			return shared;
		}
	}

	static bool IsEven( Vector3 scale ) => scale.x > 0.0f && scale.AlmostEqual( scale.x, scale.x * 0.0001f );

	/// <summary>
	/// A prop's draw as compiled vertices, moved by a transform.
	/// </summary>
	static CompiledVertex[] Compiled( LightmapGeometry.Draw draw, in GeometryTransform transform, Vector2 lightmapOffset )
	{
		var vertices = new CompiledVertex[draw.Vertices.Length];

		for ( int i = 0; i < vertices.Length; i++ )
		{
			ref readonly var vertex = ref draw.Vertices[i];

			vertices[i] = new CompiledVertex
			{
				Position = transform.Position( vertex.Position ),
				Normal = transform.Normal( vertex.Normal ),
				Tangent = transform.Tangent( vertex.Tangent ),
				Texcoord = new Vector2( vertex.TexCoord0.x, vertex.TexCoord0.y ),
				Texcoord1 = new Vector2( vertex.TexCoord1.x, vertex.TexCoord1.y ),
				LightmapUv = draw.Uvs is null ? default : draw.Uvs[i] + lightmapOffset,
				Color = vertex.Color,
			};
		}

		return vertices;
	}

	/// <summary>
	/// Add a prop's selected LOD draw calls to the groups, one chunk per draw call: in world space, or in the prop's own
	/// when the scene has <paramref name="copies"/> of it.
	/// All or nothing, like the map compiler - a prop we can only partially compile keeps drawing itself.
	/// A baked prop is read as its lightmapped copy draws it, so it lands in the lightmap where the bake put it.
	/// </summary>
	static bool TryCompileProp( ModelRenderer renderer, Dictionary<GroupKey, List<Chunk>> groups, PropCopies copies )
	{
		var model = renderer.Model;
		var lod = renderer.LightmapLod;
		var lightmap = renderer.Lightmap;

		var draws = lightmap is not null
			? LightmapGeometry.Unwrap( model, renderer.BodyGroups, lod, renderer.WorldScale, lightmap.LuxelSize )
			: LightmapGeometry.Read( model, renderer.BodyGroups, lod );

		if ( draws is not { Length: > 0 } )
		{
			Log.Warning( $"Compile Scene: couldn't read {model.ResourceName}, leaving it alone." );
			return false;
		}

		var world = renderer.WorldTransform;
		var transform = new GeometryTransform( world );
		var material = renderer.MaterialOverride;
		var swap = LightmapGeometry.MaterialSwap( model, renderer.MaterialGroup );
		var tint = renderer.Tint;
		var tags = TagKey( renderer.GameObject );
		var lightmapOffset = lightmap is not null ? renderer.LightmapOffset.Value : Vector2.Zero;

		// A fragment's transform moves, turns and scales evenly. Any stretching stays in the vertices
		var repeated = copies.Contains( renderer );
		var even = IsEven( world.Scale );

		foreach ( var mesh in draws )
		{
			var draw = material ?? swap( mesh.Material );
			var preserveOrigin = PropOrigin( draw );

			// A stream the model never had reads back as a default, and including that default
			// would light up a shader path the prop doesn't take.
			var streams = mesh.ModelStreams ? CompiledStreams.Model : CompiledStreams.None;

			// Translucent geometry is drawn as models, which sort as they always have
			if ( repeated && !IsTranslucent( draw ) )
			{
				var stretch = even || preserveOrigin ? Vector3.One : world.Scale;
				var (shared, sharedBounds) = copies.Read( mesh, stretch );
				Add( groups, draw, tint, tags, lightmap is not null, shared, mesh.Indices, streams, even || preserveOrigin ? world : world.WithScale( 1.0f ),
					preserveOrigin ? model.Bounds : sharedBounds, shared: true, lightmapOffset );
				continue;
			}

			var vertices = Compiled( mesh, preserveOrigin ? new GeometryTransform( Transform.Zero ) : transform, lightmapOffset );

			Add( groups, draw, tint, tags, lightmap is not null, vertices, mesh.Indices, streams, preserveOrigin ? world : Transform.Zero,
				preserveOrigin ? model.Bounds : Bounds( vertices ) );
		}

		return true;
	}
}
