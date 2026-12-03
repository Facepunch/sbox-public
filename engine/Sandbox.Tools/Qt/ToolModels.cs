using System;
using System.Runtime.InteropServices;
using ObjectFlags = Sandbox.Rendering.SceneObjectFlags;

namespace Editor;

/// <summary>
/// The model objects native tools keep (<c>CToolSceneModelObject</c>, <c>IToolSceneHost::CreateModel</c>): managed scene
/// objects, a <see cref="SceneModel"/> for one the tool poses, in the tool's world, which native changes only through the
/// host table. Each push carries the whole state native keeps (<see cref="ToolSceneHost.ModelState"/>); what changed since
/// the last is applied. Flags are applied as native changed them: the translucency and material flags managed code works
/// out from the model stay its own, as native's scene object kept them beside the tool's. The lighting origin is kept but
/// not applied: Borealis read it only from objects drawing a map's model, which a tool's never were.
/// </summary>
internal static unsafe class ToolModels
{
	sealed class Entry
	{
		public SceneObject Object;
		public ToolSceneHost.ModelState State;
		public string MaterialGroup = "";
		public int MaterialOverrides;
		public Material Whole;
		public Transform[] LocalBones;
		public VertexStream[] Streams = [];
	}

	/// <summary>An extra vertex stream a tool gave a draw (Hammer's baked vertex lighting), copied.</summary>
	internal readonly record struct VertexStream( int Mesh, int DrawCall, uint Name, int PrimitiveFlags, int VertexSize, byte[] Vertices );

	static readonly Dictionary<int, Entry> entries = new();
	static readonly object gate = new();
	static int lastHandle;

	/// <summary>How many model objects native tools keep now.</summary>
	internal static int Count
	{
		get
		{
			lock ( gate ) return entries.Count;
		}
	}

	/// <summary>Model objects made so far, and pushes (state, materials, pose) to them (checks).</summary>
	internal static int Made, Pushes;

	/// <summary>The scene object behind a handle, or null.</summary>
	internal static SceneObject Get( int handle )
	{
		lock ( gate ) return entries.TryGetValue( handle, out var entry ) ? entry.Object : null;
	}

	/// <summary>The extra vertex streams a model object carries (checks).</summary>
	internal static IReadOnlyList<VertexStream> StreamsOf( int handle )
	{
		lock ( gate ) return entries.TryGetValue( handle, out var entry ) ? entry.Streams : [];
	}

	/// <summary>Make one in <paramref name="world"/>; its handle, never 0.</summary>
	internal static int Create( SceneWorld world, Model model, bool animated, in ToolSceneHost.ModelState state )
	{
		ArgumentNullException.ThrowIfNull( world );
		ArgumentNullException.ThrowIfNull( model );

		var sceneObject = SceneObject.ForTool( world, model, animated, ToTransform( state.Transform ), (ObjectFlags)state.Flags, state.MeshGroupMask );
		var entry = new Entry { Object = sceneObject, State = state };

		// The rest of the state from native's defaults: as if changed from them
		var defaults = state;
		defaults.Tint = new Vector4( 1, 1, 1, 1 );
		defaults.HasLightingOrigin = 0;
		defaults.LayerMatchId = 0;
		defaults.Lod = -1;
		defaults.RenderingEnabled = 1;
		defaults.Batchable = 1;
		entry.State = defaults;
		Apply( entry, state );

		lock ( gate )
		{
			if ( ++lastHandle <= 0 ) lastHandle = 1;
			entries[lastHandle] = entry;
			Made++;
			return lastHandle;
		}
	}

	/// <summary>Native's state for it now.</summary>
	internal static void SetState( int handle, in ToolSceneHost.ModelState state )
	{
		if ( Find( handle ) is not { } entry ) return;

		Apply( entry, state );
		Pushes++;
	}

	static void Apply( Entry entry, in ToolSceneHost.ModelState state )
	{
		var so = entry.Object;
		ref var last = ref entry.State;

		if ( !state.Transform.Equals( last.Transform ) || so.Transform != ToTransform( state.Transform ) )
		{
			so.Transform = ToTransform( state.Transform );
			if ( entry.LocalBones is not null ) Pose( entry, null );
		}

		// Only the flags native changed: the ones managed code works out stay as they are
		var changed = (ObjectFlags)(state.Flags ^ last.Flags) & ~SceneObject.InternalFlags;
		if ( changed != 0 ) so.ChangeFlags( (ObjectFlags)state.Flags, changed );

		if ( state.MeshGroupMask != last.MeshGroupMask || so.MeshGroupMask != state.MeshGroupMask ) so.MeshGroupMask = state.MeshGroupMask;
		if ( state.Tint != last.Tint ) so.ColorTint = new Color( state.Tint.x, state.Tint.y, state.Tint.z, state.Tint.w );
		if ( state.LayerMatchId != last.LayerMatchId ) so.SetToolLayerMatch( state.LayerMatchId );
		if ( state.Lod != last.Lod ) so.LodOverride = state.Lod;
		if ( state.RenderingEnabled != last.RenderingEnabled ) so.RenderingEnabled = state.RenderingEnabled != 0;
		if ( state.Batchable != last.Batchable ) so.Batchable = state.Batchable != 0;

		var group = state.MaterialGroup == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8( state.MaterialGroup ) ?? "";
		if ( group != entry.MaterialGroup )
		{
			entry.MaterialGroup = group;
			so.SetMaterialGroup( group );
		}

		last = state;
		last.MaterialGroup = IntPtr.Zero; // native's string is only valid during the call
	}

	/// <summary>Its material overrides: one for every draw, then one per material of the model by index (null for none).</summary>
	internal static void SetMaterials( int handle, Material whole, Material[] byIndex )
	{
		if ( Find( handle ) is not { } entry ) return;

		var so = entry.Object;
		if ( whole != entry.Whole )
		{
			entry.Whole = whole;
			so.SetMaterialOverride( whole );
		}

		var count = Math.Max( byIndex.Length, entry.MaterialOverrides );
		for ( int i = 0; i < count; i++ )
			so.SetMaterialOverrideByIndex( i, i < byIndex.Length ? byIndex[i] : null );

		entry.MaterialOverrides = byIndex.Length;
		Pushes++;
	}

	/// <summary>Its bones in object space; placed by its transform now and whenever it moves.</summary>
	internal static void SetBones( int handle, ReadOnlySpan<Transform> local )
	{
		if ( Find( handle ) is not { } entry ) return;

		entry.LocalBones = local.ToArray();
		Pose( entry, null );
		Pushes++;
	}

	/// <summary>Its flex controllers' weights.</summary>
	internal static void SetFlex( int handle, ReadOnlySpan<float> weights )
	{
		if ( Find( handle ) is not { } entry || entry.Object is not SceneModel model ) return;

		model.SetToolPose( default, weights );
		Pushes++;
	}

	/// <summary>Its extra vertex streams, kept for its draws.</summary>
	internal static void SetVertexStreams( int handle, VertexStream[] streams )
	{
		if ( Find( handle ) is not { } entry ) return;

		entry.Streams = streams;
		Pushes++;
	}

	/// <summary>Delete it.</summary>
	internal static void Delete( int handle )
	{
		Entry entry;
		lock ( gate )
		{
			if ( !entries.Remove( handle, out entry ) ) return;
		}

		entry.Object.Delete();
	}

	static Entry Find( int handle )
	{
		lock ( gate ) return entries.TryGetValue( handle, out var entry ) ? entry : null;
	}

	static void Pose( Entry entry, float[] flex )
	{
		if ( entry.Object is not SceneModel model || entry.LocalBones is not { } local ) return;

		var transform = model.Transform;
		var world = new Transform[local.Length];
		for ( int i = 0; i < local.Length; i++ ) world[i] = transform.ToWorld( local[i] );
		model.SetToolPose( world, flex );
	}

	/// <summary>
	/// A native <c>matrix3x4_t</c> (rows; the axes in the first three columns, the position in the last) as a transform.
	/// </summary>
	internal static Transform ToTransform( in Matrix3x4 m )
	{
		var x = new Vector3( m.Row0.x, m.Row1.x, m.Row2.x );
		var y = new Vector3( m.Row0.y, m.Row1.y, m.Row2.y );
		var z = new Vector3( m.Row0.z, m.Row1.z, m.Row2.z );
		var scale = new Vector3( x.Length, y.Length, z.Length );
		if ( scale.x <= 0 || scale.y <= 0 || scale.z <= 0 ) return new Transform( new Vector3( m.Row0.w, m.Row1.w, m.Row2.w ), Rotation.Identity, 0 );

		if ( Vector3.Dot( Vector3.Cross( x, y ), z ) < 0 ) scale = scale.WithX( -scale.x );
		var rotation = Rotation.LookAt( x / scale.x, z / scale.z );
		return new Transform( new Vector3( m.Row0.w, m.Row1.w, m.Row2.w ), rotation, scale );
	}
}
