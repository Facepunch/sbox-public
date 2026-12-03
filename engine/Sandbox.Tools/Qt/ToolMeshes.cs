using Sandbox.Rendering;
using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// Native tool mesh objects (<c>CToolSceneMeshObject</c>, toolscene/itoolscenehost.h): managed scene objects with no draws
/// of their own, whose state native pushes (<see cref="ToolSceneHost.MeshObjectState"/>) and which hand over what they
/// draw as CPU vertices and indices (<see cref="ToolSceneHost.Mesh"/>): the material editor's preview shapes, ModelDoc's
/// mesh streams, collision and constraint displays, Hammer's wireframes, selected faces, cables, overlays, iso surfaces
/// and vis clusters. The data is copied here, by object. Views draw it in one of two ways: tool scene views draw triangle
/// meshes as models of the data (<see cref="GiveModels"/>), and every view draws the rest as tool lines and triangles in
/// their override colour (<see cref="Geometry"/>), as Hammer's views draw all of them.
/// </summary>
internal static class ToolMeshes
{
	/// <summary>One object's data, in its own space.</summary>
	internal sealed class Entry
	{
		public Material Material;
		public int VertsPerPrimitive;
		public Vertex[] Vertices;

		/// <summary>Into <see cref="Vertices"/>, a whole number of primitives.</summary>
		public int[] Indices;

		/// <summary>The object's native <c>CRenderAttributes</c>.</summary>
		public IntPtr Attributes;
		public BBox Bounds;

		/// <summary>The model made of it (<see cref="GiveModels"/>), once asked for; null for none.</summary>
		public Model Model;
		public bool ModelMade;
	}

	/// <summary>A mesh object: its scene object and the state native last pushed.</summary>
	sealed class MeshObject
	{
		public SceneObject Object;
		public ToolSceneHost.MeshObjectState State;
	}

	static readonly Dictionary<SceneObject, Entry> meshes = new();
	static readonly Dictionary<int, MeshObject> objects = new();
	static readonly List<Model> retired = new();
	static readonly object sync = new();
	static int lastHandle;

	/// <summary>How many mesh objects native tools keep now.</summary>
	internal static int ObjectCount
	{
		get
		{
			lock ( sync ) return objects.Count;
		}
	}

	/// <summary>The scene object behind a handle, or null.</summary>
	internal static SceneObject Get( int handle )
	{
		lock ( sync ) return objects.TryGetValue( handle, out var made ) ? made.Object : null;
	}

	/// <summary>Make one in <paramref name="world"/> with native's state; its handle, never 0.</summary>
	internal static int Create( SceneWorld world, in ToolSceneHost.MeshObjectState state )
	{
		ArgumentNullException.ThrowIfNull( world );

		var sceneObject = SceneObject.ForToolMesh( world, ToolModels.ToTransform( state.Transform ), (SceneObjectFlags)state.Flags,
			new BBox( state.BoundsMin, state.BoundsMax ) );
		var made = new MeshObject { Object = sceneObject, State = state };

		// The rest of the state from a new object's: as if changed from it
		made.State.Tint = new Vector4( 1, 1, 1, 1 );
		made.State.LayerMatchId = 0;
		made.State.RenderingEnabled = 1;
		Apply( made, state );

		lock ( sync )
		{
			if ( ++lastHandle <= 0 ) lastHandle = 1;
			objects[lastHandle] = made;
			return lastHandle;
		}
	}

	/// <summary>Native's state for it now.</summary>
	internal static void SetState( int handle, in ToolSceneHost.MeshObjectState state )
	{
		MeshObject made;
		lock ( sync )
		{
			if ( !objects.TryGetValue( handle, out made ) ) return;
		}

		Apply( made, state );
	}

	static void Apply( MeshObject made, in ToolSceneHost.MeshObjectState state )
	{
		var so = made.Object;
		ref var last = ref made.State;

		if ( !state.Transform.Equals( last.Transform ) ) so.Transform = ToolModels.ToTransform( state.Transform );

		var changed = (SceneObjectFlags)(state.Flags ^ last.Flags) & ~SceneObject.InternalFlags;
		if ( changed != 0 ) so.ChangeFlags( (SceneObjectFlags)state.Flags, changed );

		if ( state.Tint != last.Tint ) so.ColorTint = new Color( state.Tint.x, state.Tint.y, state.Tint.z, state.Tint.w );
		if ( state.LayerMatchId != last.LayerMatchId ) so.SetToolLayerMatch( state.LayerMatchId );
		if ( state.RenderingEnabled != last.RenderingEnabled ) so.RenderingEnabled = state.RenderingEnabled != 0;
		if ( state.BoundsMin != last.BoundsMin || state.BoundsMax != last.BoundsMax ) so.Bounds = new BBox( state.BoundsMin, state.BoundsMax );

		last = state;
	}

	/// <summary>Delete it, its data and the model made of it.</summary>
	internal static void Delete( int handle )
	{
		MeshObject made;
		lock ( sync )
		{
			if ( !objects.Remove( handle, out made ) ) return;
			if ( meshes.Remove( made.Object, out var entry ) && entry.Model is not null ) retired.Add( entry.Model );
		}

		made.Object.Delete();
	}

	/// <summary>How many objects have data, for checks.</summary>
	internal static int Count
	{
		get
		{
			lock ( sync ) return meshes.Count;
		}
	}

	/// <summary>
	/// Copy <paramref name="mesh"/> out: each vertex's position, normal, tangent, first texture coordinate and colour as a
	/// <see cref="Vertex"/>, and its indices (or the vertices in order) trimmed to whole primitives, out of range ones as 0.
	/// Null for data with nothing to draw.
	/// </summary>
	internal static unsafe Entry Read( ToolSceneHost.Mesh* mesh, Material material )
	{
		if ( mesh is null || mesh->Vertices == IntPtr.Zero || mesh->VertexCount <= 0 || mesh->VertexSize <= 0 || mesh->Position < 0 ) return null;
		if ( mesh->VertsPerPrimitive != 2 && mesh->VertsPerPrimitive != 3 ) return null;

		var stride = mesh->VertexSize;
		var source = (byte*)mesh->Vertices;
		var vertices = new Vertex[mesh->VertexCount];
		var mins = new Vector3( float.MaxValue );
		var maxs = new Vector3( float.MinValue );
		for ( int i = 0; i < vertices.Length; i++ )
		{
			var at = source + (long)i * stride;
			ref var vertex = ref vertices[i];
			vertex.Position = *(Vector3*)(at + mesh->Position);
			vertex.Normal = mesh->Normal >= 0 ? *(Vector3*)(at + mesh->Normal) : Vector3.Up;
			vertex.Tangent = mesh->Tangent < 0 ? new Vector4( 1, 0, 0, 1 )
				: mesh->TangentSize >= 4 ? *(Vector4*)(at + mesh->Tangent)
				: new Vector4( *(Vector3*)(at + mesh->Tangent), 1 );
			if ( mesh->TexCoord >= 0 )
			{
				var uv = (float*)(at + mesh->TexCoord);
				vertex.TexCoord0 = new Vector4( uv[0], uv[1], mesh->TexCoordSize > 2 ? uv[2] : 0, mesh->TexCoordSize > 3 ? uv[3] : 0 );
			}
			vertex.Color = mesh->Color >= 0 ? *(Color32*)(at + mesh->Color) : Color32.White;
			mins = Vector3.Min( mins, vertex.Position );
			maxs = Vector3.Max( maxs, vertex.Position );
		}

		var count = mesh->Indices != IntPtr.Zero ? mesh->IndexCount : vertices.Length;
		count -= count % mesh->VertsPerPrimitive;
		if ( count <= 0 ) return null;

		var indices = new int[count];
		for ( int i = 0; i < count; i++ )
		{
			int index = mesh->Indices == IntPtr.Zero ? i
				: mesh->IndexSize == 2 ? ((ushort*)mesh->Indices)[i]
				: (int)((uint*)mesh->Indices)[i];
			indices[i] = index >= 0 && index < vertices.Length ? index : 0;
		}

		return new Entry
		{
			Material = material,
			VertsPerPrimitive = mesh->VertsPerPrimitive,
			Vertices = vertices,
			Indices = indices,
			Attributes = mesh->Attributes,
			Bounds = new BBox( mins, maxs ),
		};
	}

	/// <summary>What the mesh object behind <paramref name="handle"/> draws from now on; null for nothing. False for no such object.</summary>
	internal static bool Set( int handle, Entry entry )
	{
		lock ( sync )
		{
			if ( !objects.TryGetValue( handle, out var made ) ) return false;

			if ( meshes.Remove( made.Object, out var old ) && old.Model is not null ) retired.Add( old.Model );
			if ( entry is not null ) meshes[made.Object] = entry;
			return true;
		}
	}

	/// <summary>Whether <paramref name="sceneObject"/> is a native tool's mesh object with data that draws this frame (shown, not deleted).</summary>
	internal static bool Drawn( SceneObject sceneObject )
	{
		lock ( sync )
		{
			if ( !meshes.ContainsKey( sceneObject ) ) return false;
		}

		return sceneObject.IsValid() && sceneObject.RenderingEnabled;
	}

	/// <summary><paramref name="sceneObject"/>'s data, or null.</summary>
	internal static Entry Get( SceneObject sceneObject )
	{
		lock ( sync ) return meshes.GetValueOrDefault( sceneObject );
	}

	/// <summary>
	/// Models for <paramref name="world"/>'s triangle meshes that have none yet (tool scene views draw them as models: the
	/// material editor's preview shapes, ModelDoc's mesh streams), drawn with their material.
	/// </summary>
	public static void GiveModels( SceneWorld world )
	{
		Forget();

		SceneObject[] inWorld;
		lock ( sync )
		{
			inWorld = objects.Values.Where( x => x.Object.World == world ).Select( x => x.Object ).ToArray();
		}

		foreach ( var sceneObject in inWorld )
		{
			var entry = Get( sceneObject );
			if ( entry is null )
			{
				// Its data went: so does its model
				if ( sceneObject.BufferObjectModel is not null )
				{
					sceneObject.BufferObjectModel = null;
					if ( world.Render is not null ) sceneObject.NotifyChanged( SceneObjectChange.Model );
				}
				continue;
			}

			if ( entry.ModelMade && sceneObject.BufferObjectModel == entry.Model ) continue;

			if ( !entry.ModelMade )
			{
				entry.ModelMade = true;
				entry.Model = entry.VertsPerPrimitive == 3 && entry.Material is not null ? MakeModel( entry ) : null;
			}

			sceneObject.BufferObjectModel = entry.Model;
			if ( world.Render is not null ) sceneObject.NotifyChanged( SceneObjectChange.Model );
		}
	}

	static Model MakeModel( Entry entry )
	{
		var mesh = new Mesh( entry.Material );
		mesh.CreateVertexBuffer<Vertex>( entry.Vertices.Length, entry.Vertices.AsSpan() );
		mesh.CreateIndexBuffer( entry.Indices.Length, entry.Indices.AsSpan() );
		mesh.Bounds = entry.Bounds;
		return Model.Builder.AddMesh( mesh ).Create();
	}

	/// <summary>The models of objects deleted, and models replaced.</summary>
	static void Forget()
	{
		Model[] models;
		lock ( sync )
		{
			if ( retired.Count == 0 ) return;
			models = retired.ToArray();
			retired.Clear();
		}

		foreach ( var model in models )
			model.Destroy();
	}

	/// <summary><c>ToolRenderingLayer_t</c>'s layer match ids, by layer (0, automatic, has none).</summary>
	static readonly uint[] ToolLayerIds =
	[
		0,
		new StringToken( "Tools_Opaque" ).Value,
		new StringToken( "Tools_PreTranslucent" ).Value,
		new StringToken( "Tools_Translucent" ).Value,
		new StringToken( "Tools_Unlit_Opaque" ).Value,
		new StringToken( "Tools_Unlit_Wireframe" ).Value,
		new StringToken( "Tools_Unlit_Translucent" ).Value,
		new StringToken( "Tools_Unlit_PostTranslucent" ).Value,
		new StringToken( "Tools_Unlit_OpaqueNOZ" ).Value,
		new StringToken( "Tools_Unlit_TranslucentNOZ" ).Value,
		new StringToken( "Tools_Unlit_Overlay0" ).Value,
		new StringToken( "Tools_Unlit_Overlay1" ).Value,
		new StringToken( "Tools_Unlit_Overlay2" ).Value,
		new StringToken( "Tools_Unlit_Overlay3" ).Value,
		new StringToken( "Tools_ScreenSpace" ).Value,
		new StringToken( "Tools_ScreenSpace_Overlay" ).Value,
	];

	/// <summary>The tool layer a layer match id names, or -1 for none of them.</summary>
	internal static int ToolLayerOf( uint layerMatchId )
	{
		if ( layerMatchId == 0 ) return -1;
		for ( int i = 1; i < ToolLayerIds.Length; i++ )
		{
			if ( ToolLayerIds[i] == layerMatchId ) return i;
		}
		return -1;
	}

	static readonly StringToken OverrideColorName = "g_vOverrideColor";
	static readonly StringToken OverrideFactorName = "g_OverrideColorFactor";

	/// <summary>
	/// The colour tools_wireframe and tools_selection_overlay draw a mesh object in, from its attributes: white towards its
	/// override colour by its override factor.
	/// </summary>
	internal static Color32 ColorOf( IntPtr nativeAttributes )
	{
		if ( nativeAttributes == IntPtr.Zero ) return Color32.White;

		NativeEngine.CRenderAttributes attributes = nativeAttributes;
		var over = attributes.GetVector4DValue( OverrideColorName, new Vector4( 1, 1, 1, 1 ) );
		var factor = attributes.GetFloatValue( OverrideFactorName, 0 );
		return OverrideColor( over, factor );
	}

	internal static Color32 OverrideColor( Vector4 over, float factor )
	{
		static byte Channel( float white, float value, float t ) => (byte)Math.Clamp( (white + (value - white) * t) * 255.0f + 0.5f, 0, 255 );
		return new Color32( Channel( 1, over.x, factor ), Channel( 1, over.y, factor ), Channel( 1, over.z, factor ), Channel( 1, over.w, factor ) );
	}

	/// <summary>
	/// <paramref name="entry"/>'s primitives as tool vertices in world space (<paramref name="transform"/>), in
	/// <paramref name="color"/>, each primitive's first vertex as its texture coordinate (dashed lines measure from it), into
	/// <paramref name="destination"/>, which has room for its index count.
	/// </summary>
	internal static void Geometry( Entry entry, Transform transform, Color32 color, Span<ToolSceneViews.ToolVertex> destination )
	{
		var per = entry.VertsPerPrimitive;
		var scale = transform.Scale;
		var inverseScale = new Vector3( scale.x != 0 ? 1 / scale.x : 0, scale.y != 0 ? 1 / scale.y : 0, scale.z != 0 ? 1 / scale.z : 0 );
		for ( int i = 0; i < entry.Indices.Length; i++ )
		{
			ref readonly var source = ref entry.Vertices[entry.Indices[i]];
			ref var vertex = ref destination[i];
			vertex.Position = transform.PointToWorld( source.Position );
			vertex.Normal = (transform.Rotation * (source.Normal * inverseScale)).Normal;
			vertex.Tangent = new Vector4( 1, 0, 0, 1 );
			vertex.Color = color;
			vertex.TexCoord = destination[i - i % per].Position;
		}
	}
}
