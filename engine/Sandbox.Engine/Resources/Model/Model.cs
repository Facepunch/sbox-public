using NativeEngine;
using Sandbox.Engine;
using Sandbox.Engine.Utility.RayTrace;

namespace Sandbox;

/// <summary>
/// A model.
/// </summary>
public sealed partial class Model : Resource
{
	internal IModel native;
	internal bool procedural;

	public override bool IsValid => native.IsValid;

	/// <summary>
	/// Private constructor, use <see cref="FromNative(IModel, bool, string)"/>
	/// </summary>
	private Model( IModel native, string name, bool procedural )
	{
		if ( native.IsNull ) throw new Exception( "Model pointer cannot be null!" );

		this.native = native;
		this.Name = name;
		this.procedural = procedural;
		_animationGraph = new( LoadAnimationGraph );

		RegisterWeakResourceId( Name, native.GetGuid() );
	}

	/// <summary>Held to take <see cref="native"/> away or to copy its handle: a worker saves a model the main thread can destroy.</summary>
	readonly System.Threading.Lock nativeLock = new();

	internal override void Destroy()
	{
		IModel n;
		lock ( nativeLock )
		{
			n = native;
			native = default;
		}

		if ( !n.IsNull )
		{
			MainThread.Queue( () =>
			{
				// A new wrapper may already own this binding by the time a finalizer runs here.
				var binding = n.GetBindingPtr().ToInt64();
				if ( NativeResourceCache.TryPeek<Model>( binding, out var cached ) && cached == this )
					NativeResourceCache.Remove( binding );

				n.DestroyStrongHandle();
			} );
		}

		base.Destroy();
	}

	/// <summary>
	/// Called when the resource is reloaded. We should clear any cached values.
	/// </summary>
	internal override void OnReloaded()
	{
		_data?.Dispose();
		_data = null;

		_physics?.Dispose();
		_physics = default;
		_physicsBounds = null;
		_poseBoxes = null;

		_morphs?.Dispose();
		_morphs = null;

		_attachments?.Dispose();
		_attachments = default;

		_animationNames?.Clear();
		_animationNames = default;

		_boneMaskNames?.Clear();
		_boneMaskNames = default;

		_animationGraph = new( LoadAnimationGraph );

		_sequenceNames?.Clear();
		_sequenceNames = default;

		_materials = default;

		_bones = default;
		_hitboxset = default;

		_parts?.Dispose();
		_parts = default;

		DataCache?.Clear();

		BaseModel = default;

		MeshInfo = null;
		ResetTraceTriangles();

		// Native gave every scene object of it new mesh instances: their managed draws and flags follow
		SceneObject.ModelReloaded( this );

		Rendering.LightmapGeometry.Forget( this );

		IToolsDll.Current?.RunEvent( "model.reload", this );

		foreach ( var scene in Scene.AllIncludingUnlisted )
		{
			using var scope = scene.Push();

			var components = scene.GetAllComponents<IHasModel>();
			foreach ( var c in components )
			{
				if ( c.Model != this ) continue;

				c.OnModelReloaded();
			}
		}
	}

	/// <summary>
	/// Whether this model is an error model or invalid or not.
	/// </summary>
	public override bool IsError => native.IsNull || !native.IsStrongHandleValid() || native.IsError() || this == Error;

	/// <summary>
	/// Name of the model, usually being its file path.
	/// </summary>
	public string Name { get; internal set; }

	/// <summary>
	/// Whether this model is procedural, i.e. it was created at runtime via <see cref="ModelBuilder.Create"/>.
	/// </summary>
	public bool IsProcedural => procedural;

	/// <summary>
	/// Total number of meshes this model is made out of.
	/// </summary>
	public int MeshCount => native.GetNumMeshes();

	/// <summary>
	/// The highest LOD index used by this model, or -1 if the model has no effective LODs (all meshes enabled at all levels).
	/// </summary>
	internal int MaxLodLevel => native.ComputeMaxLODLevelUsedByModel();

	/// <summary>
	/// Returns the LOD level for a given screen size in pixels and object scale.
	/// Uses the same calculation as the standard rendering pipeline.
	/// </summary>
	internal int GetLodLevelForScreenSize( float screenWidthInPixels, float scale = 1f )
	{
		return native.LODLevelForScreenSize( screenWidthInPixels, scale );
	}

	/// <summary>
	/// Returns the switch distances for each LOD level, as defined by the model.
	/// </summary>
	internal float[] GetLodSwitchDistances()
	{
		var count = native.GetLODSwitchDistanceCount();
		var distances = new float[count];
		for ( int i = 0; i < count; i++ )
			distances[i] = native.GetLODSwitchDistance( i );
		return distances;
	}

	/// <summary>
	/// Trace against the triangles in this mesh
	/// </summary>
	public MeshTraceRequest Trace => new() { targetModel = this };

	/// <summary>
	/// Base model of this model if one was used.
	/// </summary>
	internal Model BaseModel
	{
		get => field ??= FromNative( native.GetBaseModel() );
		set;
	}

	/// <summary>
	/// Path of the <see cref="Animation.Skeleton"/> this model's animation is authored against, if it names one.
	/// </summary>
	public string SkeletonName => native.GetSkeletonName();
}

internal interface IHasModel
{
	/// <summary>
	/// The <see cref="Model"/> associated with this object.
	/// </summary>
	Model Model { get; }

	/// <summary>
	/// Called by the engine when the associated <see cref="Model"/> is reloaded.
	/// Implementing classes should clear or update any cached data that depends on the model.
	/// </summary>
	void OnModelReloaded();
}
