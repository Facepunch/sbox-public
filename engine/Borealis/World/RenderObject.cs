namespace Borealis;

/// <summary>
/// World object drawn by its type's render feature, equivalent to native's <c>CSceneObject</c>.
/// </summary>
public abstract class RenderObject
{
	/// <summary>
	/// The world this is in, or null. Worlds that draw this world as a sub-world (<see cref="RenderWorld.Include"/>) hold it too.
	/// </summary>
	public RenderWorld World { get; internal set; }

	/// <summary>
	/// Slot in <see cref="World"/>'s dense arrays. Changes when another object is removed. Its slot in a world that holds it as a
	/// sub-world's is <see cref="IndexIn"/>.
	/// </summary>
	internal int Index { get; set; } = -1;

	/// <summary>
	/// Set when resident lists can hold this index. Stays set so later slot moves always invalidate those lists.
	/// </summary>
	internal bool MayBeResident;

	// The worlds that hold this as one of a sub-world's objects, and its slot in each
	(RenderWorld World, int Index)[] hosts = [];
	int hostCount;

	/// <summary>
	/// Its slot in <paramref name="world"/>'s dense arrays: its own world's, or one holding its world as a sub-world. -1 when
	/// that world doesn't hold it.
	/// </summary>
	internal int IndexIn( RenderWorld world )
	{
		if ( ReferenceEquals( World, world ) ) return Index;
		for ( int i = 0; i < hostCount; i++ )
		{
			if ( ReferenceEquals( hosts[i].World, world ) ) return hosts[i].Index;
		}

		return -1;
	}

	/// <summary>
	/// Note its slot in <paramref name="world"/> (its own or a host), when the world moves it.
	/// </summary>
	internal void SetIndexIn( RenderWorld world, int index )
	{
		if ( ReferenceEquals( World, world ) )
		{
			Index = index;
			return;
		}

		for ( int i = 0; i < hostCount; i++ )
		{
			if ( ReferenceEquals( hosts[i].World, world ) ) hosts[i].Index = index;
		}
	}

	/// <summary>
	/// Record the slot assigned by the host world.
	/// </summary>
	internal void AddHost( RenderWorld world, int index )
	{
		if ( hostCount == hosts.Length ) Array.Resize( ref hosts, Math.Max( 2, hosts.Length * 2 ) );
		hosts[hostCount++] = (world, index);
	}

	/// <summary>
	/// Remove the host world and its slot.
	/// </summary>
	internal void RemoveHost( RenderWorld world )
	{
		for ( int i = 0; i < hostCount; i++ )
		{
			if ( !ReferenceEquals( hosts[i].World, world ) ) continue;
			hosts[i] = hosts[--hostCount];
			hosts[hostCount] = default;
			return;
		}
	}

	/// <summary>
	/// How many worlds hold it as a sub-world's (<see cref="HostAt"/>).
	/// </summary>
	internal int HostCount => hostCount;

	internal RenderWorld HostAt( int i ) => hosts[i].World;

	/// <summary>
	/// Whether a world that holds it is being rendered: its own, or one holding it as a sub-world's. Its changes wait meanwhile.
	/// </summary>
	public bool InRender
	{
		get
		{
			if ( World is { Rendering: > 0 } ) return true;
			for ( int i = 0; i < hostCount; i++ )
			{
				if ( hosts[i].World.Rendering > 0 ) return true;
			}

			return false;
		}
	}

	/// <summary>What changed, for every world holding the object (<see cref="Changed"/>).</summary>
	private protected enum WorldNote : byte
	{
		Sync,
		SyncDynamic,
		StaticCaster,
		Caster,
		Draw,
		Entry,
		Object,
	}

	/// <summary>
	/// Tell its own world and every world holding it as a sub-world's that something changed.
	/// </summary>
	private protected void Changed( WorldNote note )
	{
		// Assigning a model or ending skinning can make an existing mesh eligible for resident lists.
		var candidate = note == WorldNote.Draw && !MayBeResident && World is not null && RenderWorld.CouldBeResident( this );
		if ( candidate ) MayBeResident = true;
		if ( World is { } world )
		{
			Note( world, note );
			if ( candidate ) world.BecameResidentCandidate();
		}

		for ( int i = 0; i < hostCount; i++ )
		{
			Note( hosts[i].World, note );
			if ( candidate ) hosts[i].World.BecameResidentCandidate();
		}
	}

	void Note( RenderWorld world, WorldNote note )
	{
		switch ( note )
		{
			case WorldNote.Sync: world.Sync( this ); break;
			case WorldNote.SyncDynamic: world.SyncDynamic( this ); break;
			case WorldNote.StaticCaster: world.StaticCasterChanged( this ); break;
			case WorldNote.Caster: world.CasterChanged( this ); break;
			case WorldNote.Draw: world.DrawChanged( this ); break;
			case WorldNote.Entry: world.EntryChanged( this ); break;
			case WorldNote.Object: world.ObjectChanged( this ); break;
		}
	}

	Transform transform = Transform.Zero;
	BBox localBounds;

	/// <summary>
	/// World transform. Changes update bounds and invalidate cached shadow transforms.
	/// </summary>
	public Transform Transform
	{
		get => transform;
		set
		{
			transform = value;
			TransformVersion++;
			TransformChanged();
			Changed( WorldNote.Sync );
		}
	}

	/// <summary>The transform changed, before the world takes its bounds: for bounds in object space that depend on it.</summary>
	private protected virtual void TransformChanged() { }

	/// <summary>
	/// Transform revision used by shadow caching.
	/// </summary>
	internal int TransformVersion { get; private set; }

	/// <summary>
	/// Whether to use the spatial tree and screen-size culling. Lights opt out because their influence exceeds their bounds.
	/// </summary>
	internal virtual bool SizeCulled => true;

	/// <summary>
	/// Static object flag. Static lights cache static casters and redraw dynamic casters over them.
	/// </summary>
	public bool IsStatic
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			UpdateAnimation();
			Changed( WorldNote.SyncDynamic );
			Changed( WorldNote.StaticCaster );
			DrawChanged();
		}
	}

	/// <summary>
	/// Which of the LODs of what it draws have materials that move vertices in the shader (<see cref="GpuMaterial.AnimatesVertices"/>):
	/// those known to, with <see cref="RenderMesh.LodAnimation.Pending"/> while some aren't known yet. A custom object's
	/// materials aren't asked.
	/// </summary>
	internal virtual RenderMesh.LodAnimation MaterialAnimation => default;

	/// <summary>
	/// Which LODs animate vertices. Every LOD of one that isn't static, if any does: it's never a static caster, and its LODs
	/// aren't split between a cache and what's drawn on top, so it's drawn live whole, however long it has kept still.
	/// </summary>
	internal RenderMesh.LodAnimation Animation { get; private set; }

	/// <summary>
	/// Whether any LOD is known to animate vertices, so it has a part drawn live. A static object that does isn't a static
	/// caster (<see cref="CachesAsStatic"/>): a light's static shadow cache can't hold its motion.
	/// </summary>
	internal bool AnimatesVertices => Animation.Any;

	/// <summary>Whether every LOD is known to animate vertices: nothing of it is a static caster, at any LOD.</summary>
	internal bool AnimatesAllLods => Animation.AllAnimate;

	/// <summary>Whether <see cref="MaterialAnimation"/> isn't known yet in full: the world asks again each frame (<see cref="RenderWorld.PendingAnimation"/>).</summary>
	internal bool AnimationPending => Animation.Pending;

	/// <summary>
	/// Whether lights keep it in their static shadow caches: it's static and none of its LODs animate vertices. One that does
	/// is drawn live in every light, as a dynamic caster is. The sun's far cascade cache, which picks LODs by its own texels,
	/// keeps the LODs of it that don't (<see cref="ViewPass.SplitsLods"/>).
	/// </summary>
	internal bool CachesAsStatic => IsStatic && !AnimatesVertices;

	/// <summary>
	/// Work out <see cref="Animation"/> again, after what it comes from changed or a material that wasn't known resolved.
	/// </summary>
	internal void UpdateAnimation()
	{
		// One that isn't static keeps still but sways all the same: no settled cache can hold it either
		var animation = IsStatic ? MaterialAnimation : MaterialAnimation.Whole();

		// How many LODs there are only matters once one animates
		if ( !animation.Any ) animation = animation with { All = 0 };
		if ( animation == Animation ) return;

		var moved = animation.Animating != Animation.Animating || animation.All != Animation.All;
		Animation = animation;
		Changed( WorldNote.SyncDynamic );
		if ( !moved ) return;

		// Which LODs animate decides what the far cascade's cache holds of it as well as whether a light's does, and whether a
		// settled cache can hold one that isn't static
		Changed( IsStatic ? WorldNote.StaticCaster : WorldNote.Caster );
		DrawChanged();
	}

	/// <summary>
	/// Tell the world this changed how it casts shadows, so lights it reaches redraw their static shadow caches, and the sun's
	/// cached far cascade redraws if it holds it.
	/// </summary>
	private protected void ShadowChanged() => Changed( WorldNote.Caster );

	/// <summary>
	/// Tell the world something that decides how this draws changed, so what renderers kept of it is made again
	/// (<see cref="RenderWorld.DrawVersions"/>).
	/// </summary>
	private protected void DrawChanged() => Changed( WorldNote.Draw );

	/// <summary>
	/// Count a mesh whose attributes are read as it draws in or out of every world holding it (<see cref="RenderWorld.AttributeSources"/>).
	/// </summary>
	private protected void AttributeSourceChanged( int by )
	{
		if ( World is { } world ) world.AttributeSources += by;
		for ( int i = 0; i < hostCount; i++ ) hosts[i].World.AttributeSources += by;
	}

	/// <summary>
	/// String-token tags used by view include/exclude filters.
	/// </summary>
	public uint[] Tags
	{
		get;
		set
		{
			if ( field.AsSpan().SequenceEqual( value ) ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	} = [];

	/// <summary>
	/// Treat as tagged <c>world</c> for view filtering (<c>CSceneSystem</c> world flags).
	/// </summary>
	public bool IsWorld
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <summary>
	/// The sub-world this object belongs to in <see cref="World"/>: 0 for the world's own objects, or 1 to
	/// <see cref="RenderWorld.MaxSubWorlds"/> for one only views with its bit in <see cref="RenderView.SubWorlds"/> show. A world
	/// drawn as another's sub-world (<see cref="RenderWorld.Include"/>) is held there under the number it was given. Native
	/// draws a camera's extra worlds in its view this way, in the same layers and depth as its main world
	/// (<c>CSceneView::AddWorldToRenderList</c>).
	/// </summary>
	public int SubWorld
	{
		get;
		set
		{
			ArgumentOutOfRangeException.ThrowIfNegative( value );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( value, RenderWorld.MaxSubWorlds );
			if ( field == value ) return;
			field = value;
			World?.SetSubWorld( this, value );
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <summary>
	/// Include in game layers (inverse of <c>SCENEOBJECTFLAG_EXCLUDE_GAME_LAYER</c>). Does not affect shadow casting.
	/// </summary>
	public bool GameLayers
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Redraw in front as a viewmodel, in addition to world rendering (<c>SCENEOBJECTFLAG_GAME_OVERLAY_LAYER</c>).
	/// </summary>
	public bool Overlay
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <summary>
	/// Include in quarter-resolution bloom (<c>SCENEOBJECTFLAG_EFFECTS_BLOOM_LAYER</c>).
	/// Disable <see cref="GameLayers"/> for bloom without a visible surface.
	/// </summary>
	public bool Bloom
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Redraw above screen UI without depth (<c>SCENEOBJECTFLAG_UI_OVERLAY_LAYER</c>).
	/// </summary>
	public bool AfterUI
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Left out of cube captures (<c>SCENEOBJECTFLAG_HIDE_IN_CUBEMAPS</c>, <see cref="RenderView.Capture"/>).
	/// </summary>
	public bool HiddenInCaptures
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <summary>
	/// Exclusive layer match (<c>SceneObject.RenderLayer</c>). Overrides all layer flags, including shadows,
	/// until cleared; existing flags are retained.
	/// </summary>
	public LayerMatch LayerMatch
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <summary>
	/// Bounds in object space, before <see cref="Transform"/>.
	/// </summary>
	public BBox LocalBounds
	{
		get => localBounds;
		set
		{
			localBounds = value;
			Changed( WorldNote.Sync );
		}
	}
}

/// <summary>
/// Exclusive layer IDs, matching native's <c>SceneRenderLayer</c> and <c>StaticOverlayLayer</c>.
/// </summary>
public enum LayerMatch : byte
{
	/// <summary>
	/// Use the object's layer flags.
	/// </summary>
	None,

	/// <summary>
	/// Mesh-only static overlays after opaque geometry, sorted by <see cref="MeshObject.RenderOrder"/>.
	/// </summary>
	StaticOverlay,

	/// <summary>
	/// Depth-tested overlays after post processing.
	/// </summary>
	OverlayWithDepth,

	/// <summary>
	/// After post processing, over everything - native's <c>OverlayWithoutDepth</c>: gizmos.
	/// </summary>
	OverlayWithoutDepth,

	/// <summary>
	/// Unsupported match: draws nowhere, including shadows.
	/// </summary>
	Unsupported,

	/// <summary>Ordered tool geometry after post processing.</summary>
	ToolOverlay,

	/// <summary>Ordered screen-space tool geometry after post processing.</summary>
	ToolScreenOverlay,

	/// <summary>Opaque water that reads the scene behind it before writing surface depth.</summary>
	Water,
}
