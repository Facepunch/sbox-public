using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Per-frame bones, skinned instance IDs and compute vertex-cache updates.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	readonly List<MeshObject> skinMembers = new();

	// First transform entry per tinted object in the run being built.
	readonly List<int> tintedSlots = new();

	/// <summary>
	/// Write instance IDs in per-mesh blocks and return the first index.
	/// Each draw starts at first + <see cref="RenderMesh.BlockForLod"/> * member count.
	/// </summary>
	int WriteSkinnedInstances( RenderMesh mesh, int lod, TransformBuffer transforms )
	{
		var first = transforms.InstanceCount;
		foreach ( var m in mesh.MeshesForLod( lod ) )
		{
			foreach ( var member in CollectionsMarshal.AsSpan( skinMembers ) )
				transforms.AddInstance( member.SkinSlots[m] );
		}

		return first;
	}

	/// <summary>
	/// Per-mesh compute job with bone slot and vertex-cache destination.
	/// </summary>
	record struct SkinJob( MeshObject Object, int ModelMesh, int Slot, int VertexCacheOffset )
	{
		/// <summary>
		/// Where its deformation volumes start in the frame's volume buffer, for a deformed object.
		/// </summary>
		public int VolumeOffset;

		/// <summary>
		/// Where its anchors, per mesh bone, start in the frame's anchor buffer, for a rigidly deformed object; 0 for none.
		/// </summary>
		public int AnchorOffset;

		/// <summary>
		/// Its morphs' handle this frame (<see cref="IMorphSource.Queue"/>), or -1 when it doesn't morph.
		/// </summary>
		public int Morph;

		public readonly bool Morphed => Morph >= 0;
	}

	readonly List<SkinJob> skinJobs = new();
	int skinJobsGeneration = -1;
	TransformBuffer frameTransforms;
	GpuMaterial skinningShader;

	/// <summary>
	/// The compute shader native skins with (<c>CSceneSystem</c>'s <c>m_hCsSkinningMat</c>).
	/// </summary>
	public const string SkinningShader = "materials/dev/skinning_cs.vmat";

	/// <summary>A model mesh's <see cref="MeshObject.SkinSlots"/> entry when the vertex cache had no room for it this frame.</summary>
	const int NoCacheRoom = -2;

	/// <summary>
	/// Write bones once per mesh per frame: world pose after inverse bind pose (<c>SetupBones</c>), and take each computed
	/// mesh's vertex-cache block before any draw names its slot. Skeleton-free meshes stay rigid unless morphed or deformed.
	/// Returns false when a mesh this LOD draws found no room in the cache this frame: the object is left out of the frame's
	/// draws (the cache grows as the next frame starts) rather than drawn from a block skinned for another object.
	/// </summary>
	bool WriteBones( MeshObject obj, int lod, in Matrix objectToWorld, Color tint, TransformBuffer transforms )
	{
		if ( skinJobsGeneration != transforms.Generation )
		{
			skinJobs.Clear();
			skinJobsGeneration = transforms.Generation;
		}

		var mesh = obj.Mesh;
		if ( obj.SkinGeneration != transforms.Generation )
		{
			obj.SkinGeneration = transforms.Generation;
			if ( obj.SkinSlots.Length != mesh.ModelMeshCount ) obj.SkinSlots = new int[mesh.ModelMeshCount];
			obj.SkinSlots.AsSpan().Fill( -1 );
		}

		var objectMatrix = Matrix3x4.From( objectToWorld );

		var drawn = true;
		foreach ( var m in mesh.MeshesForLod( lod ) )
		{
			if ( obj.SkinSlots[m] != -1 )
			{
				drawn &= obj.SkinSlots[m] != NoCacheRoom;
				continue;
			}

			// Deformation and morphs require compute skinning even with one weight; a rigid mesh is skinned with no weights
			// while something morphs or deforms it, and drawn at its transform otherwise
			var skin = mesh.SkinFor( m );
			var computed = skin is not null && ((skin.BoneCount > 0 && skin.UsesVertexCache) || obj.IsDeformed || (skin.Morphs && obj.MorphSource is not null));
			if ( skin is null || (skin.BoneCount == 0 && !skin.Morphs && !computed) )
			{
				obj.SkinSlots[m] = transforms.Add( objectToWorld, tint );
				continue;
			}

			var cacheOffset = computed ? GpuContext.AllocateVertexCache( skin.VertexCount ) : -1;
			if ( computed && cacheOffset < 0 )
			{
				obj.SkinSlots[m] = NoCacheRoom;
				drawn = false;
				continue;
			}

			// A rigid mesh that morphs or is deformed: its transform and morph entry
			if ( skin.BoneCount == 0 )
			{
				var rigid = obj.SkinSlots[m] = transforms.AddMorphable( objectToWorld, tint );
				if ( computed ) AddSkinJob( obj, m, rigid, cacheOffset, transforms );
				continue;
			}

			// Its bones are worked out with the view's others once its runs are emitted (FillBones)
			var (slot, bones) = transforms.ReserveSkinned( obj, m, tint, skin.BlendWeightCount, skin.BoneCount );
			boneFills.Add( new BoneFill( obj, skin, bones, objectMatrix ) );
			boneFillCount += skin.BoneCount;
			obj.SkinSlots[m] = slot;
			if ( computed ) AddSkinJob( obj, m, slot, cacheOffset, transforms );
		}

		return drawn;
	}

	/// <summary>A skinned mesh whose bone entries <see cref="FillBones"/> writes: where they start, and its object's transform for bones its pose lacks.</summary>
	readonly record struct BoneFill( MeshObject Object, RenderMesh.MeshSkin Skin, int At, Matrix3x4 ObjectMatrix );

	readonly List<BoneFill> boneFills = new();
	int boneFillCount;

	/// <summary>Bones a view's fill must have to go across the job threads; fewer are worked out on the caller's.</summary>
	internal static int MinParallelBones { get; set; } = 8192;

	/// <summary>
	/// Write the bones the view's skinned meshes reserved (<see cref="WriteBones"/>): each the posed bone (or the bind pose at
	/// the object's transform) after its inverse bind pose. Hundreds of thousands a frame with a crowd, so across the job
	/// threads, each into its own entries.
	/// </summary>
	void FillBones( TransformBuffer transforms )
	{
		if ( boneFills.Count == 0 ) return;
		using var zone = Zones.MeshBones.Start();
		if ( Parallel && boneFillCount >= MinParallelBones && JobDispatcher.MaxDegreeOfParallelism > 1 )
			JobDispatcher.ForBatched( boneFills.Count, (Fills: boneFills, Transforms: transforms), static ( s, start, end ) => FillBoneRange( s.Fills, s.Transforms, start, end ) );
		else
			FillBoneRange( boneFills, transforms, 0, boneFills.Count );
		boneFills.Clear();
		boneFillCount = 0;
	}

	static void FillBoneRange( List<BoneFill> fills, TransformBuffer transforms, int start, int end )
	{
		var span = CollectionsMarshal.AsSpan( fills );
		for ( int i = start; i < end; i++ )
		{
			ref readonly var fill = ref span[i];
			var skin = fill.Skin;
			var worldBones = fill.Object.BoneMatrices;
			var bindPose = fill.Object.Mesh.BindPose;
			for ( int b = 0; b < skin.BoneCount; b++ )
			{
				// Posed bones, or the bind pose at the object's transform
				var master = skin.MasterBones[b];
				var world = (uint)master < (uint)worldBones.Length ? worldBones[master]
					: (uint)master < (uint)bindPose.Length ? Matrix3x4.Concat( fill.ObjectMatrix, bindPose[master] ) : fill.ObjectMatrix;
				transforms.WriteBone( fill.At + b, b == 0, Matrix3x4.Concat( world, skin.InverseBindPoses[b] ) );
			}
		}
	}

	void AddSkinJob( MeshObject obj, int modelMesh, int slot, int cacheOffset, TransformBuffer transforms )
	{
		transforms.SetVertexCacheOffset( slot, cacheOffset );
		skinJobs.Add( new SkinJob( obj, modelMesh, slot, cacheOffset ) { Morph = -1 } );
	}

	/// <summary>
	/// Finalize morph entries before upload.
	/// </summary>
	internal override void BeforeUpload( GpuContext context, TransformBuffer transforms )
	{
		frameTransforms = transforms;
		if ( skinJobsGeneration != transforms.Generation ) skinJobs.Clear();

		var jobs = CollectionsMarshal.AsSpan( skinJobs );
		var morphs = false;
		for ( int i = 0; i < jobs.Length; i++ )
		{
			// Evaluate and queue morphs (FindOrAllocateTransforms).
			ref var job = ref jobs[i];
			var skin = job.Object.Mesh.SkinFor( job.ModelMesh );
			job.Morph = skin.Morphs && job.Object.MorphSource is { } source ? source.Queue( job.Object.Mesh.Geometry, job.ModelMesh ) : -1;
			morphs |= job.Morphed;
		}

		if ( !morphs ) return;

		jobs = CollectionsMarshal.AsSpan( skinJobs );
		context.GenerateMorphs();
		for ( int i = 0; i < jobs.Length; i++ )
		{
			ref var job = ref jobs[i];
			if ( !job.Morphed ) continue;

			// An unallocated atlas rectangle must draw unmorphed.
			var subrect = GpuContext.MorphSubrect( job.Morph );
			if ( subrect.y <= 0 || subrect.w <= 0 ) job.Morph = -1;
			else transforms.SetMorphSubrect( job.Slot, subrect );
		}
	}

	/// <summary>
	/// Minimum job count that justifies recording on a separate context.
	/// </summary>
	internal static int MinWorkerSkinningJobs { get; set; } = 4;

	/// <summary>
	/// Records the frame's skinning when a worker does, submitted right after the frame's setup context.
	/// </summary>
	GpuContext skinningContext;

	/// <summary>
	/// Serial frames draw on the setup context and need skinning recorded there first.
	/// </summary>
	internal bool SkinOnWorker { get; set; }
	GpuContext skinningFrame;
	JobHandle skinning;
	bool skinningStarted;

	/// <summary>
	/// Record skinning on the setup context or on a worker after setup. Submit worker skinning immediately after setup
	/// and before render passes.
	/// </summary>
	void DispatchSkinning( GpuContext context )
	{
		if ( !PrepareSkinning( context ) ) return;

		if ( SkinOnWorker && skinJobs.Count >= MinWorkerSkinningJobs && JobDispatcher.MaxDegreeOfParallelism > 1 )
		{
			skinningFrame = context;
			return;
		}

		RecordSkinning( context );
	}

	/// <summary>
	/// Start the worker after setup finishes writing the attributes its context inherits.
	/// </summary>
	internal override void BeginSetupWork()
	{
		if ( skinningFrame is null ) return;

		skinningContext ??= RenderHost.Current.Device.CreateContext( skinningFrame );
		skinningStarted = true;
		skinning = JobDispatcher.Begin( 1, this, static ( feature, _ ) =>
		{
			using var rendering = RenderHost.Rendering( feature.Renderer.Host );
			feature.RecordSkinningOnWorker();
		} );
	}

	void RecordSkinningOnWorker()
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		var recording = GpuContext.Recording;
		try
		{
			skinningContext.BeginSegment( skinningFrame, null );
			GpuContext.Recording = skinningContext;
			RecordSkinning( skinningContext );
		}
		finally
		{
			GpuContext.Recording = recording;
		}
	}

	/// <summary>
	/// Join the worker's skinning, and submit it after the frame's setup context, or discard it with a frame that isn't
	/// submitted.
	/// </summary>
	internal override void EndSetupWork( bool submit )
	{
		if ( !skinningStarted )
		{
			skinningFrame = null;
			return;
		}

		// Joining records it here if no worker took it yet, so the frame it begins on stays set until then
		skinningStarted = false;
		try
		{
			skinning.Join();
		}
		catch
		{
			skinningContext.End();
			throw;
		}
		finally
		{
			skinningFrame = null;
		}

		if ( submit ) skinningContext.Submit();
		else skinningContext.End();
	}

	/// <summary>
	/// Sort the jobs into batches and upload their deformation data on the setup context. False when there's nothing to skin.
	/// </summary>
	bool PrepareSkinning( GpuContext context )
	{
		if ( skinJobs.Count == 0 || frameTransforms is null ) return false;

		skinningShader ??= RenderHost.Current.Device.LoadMaterial( SkinningShader );

		// Batch matching meshes; deformation/morph combos must match (CSceneSystem::CanBatchVertexCacheRequests).
		var jobs = CollectionsMarshal.AsSpan( skinJobs );
		// Sort keys group deformation and morph combos, geometry and model mesh.
		if ( skinSortKeys.Length < jobs.Length ) skinSortKeys = new ulong[Math.Max( jobs.Length, skinSortKeys.Length * 2 )];
		var keys = skinSortKeys.AsSpan( 0, jobs.Length );
		for ( int i = 0; i < jobs.Length; i++ )
		{
			ref readonly var job = ref jobs[i];
			keys[i] = (job.Object.IsDeformed ? 1UL << 63 : 0) | (job.Morphed ? 1UL << 62 : 0)
				| (ulong)(uint)RuntimeHelpers.GetHashCode( SkinningKey( job.Object.Mesh ) ) << 16 | (ushort)job.ModelMesh;
		}

		GroupByKey( jobs, keys );

		if ( batchSlots.Length < jobs.Length )
		{
			batchSlots = new int[jobs.Length];
			batchOffsets = new int[jobs.Length];
			batchVolumeOffsets = new int[jobs.Length];
			batchVolumeCounts = new int[jobs.Length];
			batchAnchorOffsets = new int[jobs.Length];
		}

		// Anchor offset zero means no rigid deformation. Remaining anchors follow the mesh's bone order.
		frameVolumes.Clear();
		frameAnchors.Clear();
		frameAnchors.Add( default );
		foreach ( ref var job in jobs )
		{
			if ( !job.Object.IsDeformed ) continue;
			job.VolumeOffset = frameVolumes.Count;
			frameVolumes.AddRange( job.Object.DeformationVolumes );

			var anchors = job.Object.DeformationAnchors;
			job.AnchorOffset = anchors.Length > 0 ? frameAnchors.Count : 0;
			if ( anchors.Length == 0 ) continue;

			// A mesh with no bones hangs from the model origin
			var masters = job.Object.Mesh.SkinFor( job.ModelMesh ).MasterBones;
			if ( masters.Length == 0 ) frameAnchors.Add( default );

			foreach ( var master in masters )
				frameAnchors.Add( (uint)master < (uint)anchors.Length ? anchors[master] : default );
		}

		skinningVolumes = frameVolumes.Count > 0 ? volumeRing.Upload( context, CollectionsMarshal.AsSpan( frameVolumes ) ) : null;
		skinningAnchors = frameVolumes.Count > 0 ? anchorRing.Upload( context, CollectionsMarshal.AsSpan( frameAnchors ) ) : null;
		return true;
	}

	GpuBuffer skinningVolumes, skinningAnchors;

	readonly Dictionary<ulong, int> skinGroups = new();
	readonly List<int> skinGroupStarts = new();
	int[] skinGroupOf = [];
	SkinJob[] groupedJobs = [];

	/// <summary>
	/// Put jobs with equal keys next to each other, in their order, which is all batching needs: a counting sort, as a frame
	/// has many jobs and few keys.
	/// </summary>
	void GroupByKey( Span<SkinJob> jobs, ReadOnlySpan<ulong> keys )
	{
		if ( skinGroupOf.Length < jobs.Length )
		{
			skinGroupOf = new int[Math.Max( jobs.Length, skinGroupOf.Length * 2 )];
			groupedJobs = new SkinJob[skinGroupOf.Length];
		}

		skinGroups.Clear();
		skinGroupStarts.Clear();
		for ( int i = 0; i < jobs.Length; i++ )
		{
			ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault( skinGroups, keys[i], out var exists );
			if ( !exists )
			{
				group = skinGroupStarts.Count;
				skinGroupStarts.Add( 0 );
			}

			skinGroupOf[i] = group;
			skinGroupStarts[group]++;
		}

		if ( skinGroupStarts.Count == 1 ) return;

		var starts = CollectionsMarshal.AsSpan( skinGroupStarts );
		for ( int g = 0, at = 0; g < starts.Length; g++ ) (starts[g], at) = (at, at + starts[g]);
		for ( int i = 0; i < jobs.Length; i++ ) groupedJobs[starts[skinGroupOf[i]]++] = jobs[i];
		groupedJobs.AsSpan( 0, jobs.Length ).CopyTo( jobs );

		// Let go of the objects they name
		groupedJobs.AsSpan( 0, jobs.Length ).Clear();
	}

	/// <summary>
	/// Record the prepared batches' dispatches, between the vertex cache's barriers.
	/// </summary>
	void RecordSkinning( GpuContext context )
	{
		var jobs = CollectionsMarshal.AsSpan( skinJobs );
		var volumeBuffer = skinningVolumes;
		var anchorBuffer = skinningAnchors;

		context.BarrierVertexCacheToWrite();
		for ( int first = 0; first < jobs.Length; )
		{
			var mesh = jobs[first].Object.Mesh;
			var key = SkinningKey( mesh );
			var modelMesh = jobs[first].ModelMesh;
			var deformed = jobs[first].Object.IsDeformed;
			var morphed = jobs[first].Morphed;

			var count = 0;
			while ( first + count < jobs.Length && SkinningKey( jobs[first + count].Object.Mesh ) == key && jobs[first + count].ModelMesh == modelMesh && jobs[first + count].Object.IsDeformed == deformed && jobs[first + count].Morphed == morphed )
			{
				ref var job = ref jobs[first + count];
				batchSlots[count] = job.Slot;
				batchOffsets[count] = job.VertexCacheOffset;
				batchVolumeOffsets[count] = job.VolumeOffset;
				batchVolumeCounts[count] = deformed ? job.Object.DeformationVolumes.Length : 0;
				batchAnchorOffsets[count] = job.AnchorOffset;
				count++;
			}

			context.DispatchSkinning( skinningShader, mesh, modelMesh, frameTransforms.Current, batchSlots.AsSpan( 0, count ), batchOffsets.AsSpan( 0, count ), mesh.SkinFor( modelMesh ).BlendWeightCount,
				deformed ? volumeBuffer : null, batchVolumeOffsets.AsSpan( 0, count ), batchVolumeCounts.AsSpan( 0, count ), anchorBuffer, batchAnchorOffsets.AsSpan( 0, count ), morphed );
			first += count;
		}
		context.BarrierVertexCacheToRead();
	}

	/// <summary>
	/// Mesh variants share skinning geometry and can batch together (<c>CSceneSystem::CanBatchVertexCacheRequests</c>).
	/// </summary>
	static object SkinningKey( RenderMesh mesh ) => (object)mesh.Geometry ?? mesh;
	ulong[] skinSortKeys = [];

	int[] batchSlots = [];
	int[] batchOffsets = [];
	int[] batchVolumeOffsets = [];
	int[] batchVolumeCounts = [];
	int[] batchAnchorOffsets = [];
	readonly List<DeformationVolume> frameVolumes = new();
	readonly UploadRing<DeformationVolume> volumeRing = new( "Borealis DeformationVolumes" );
	readonly List<Vector4> frameAnchors = new();
	readonly UploadRing<Vector4> anchorRing = new( "Borealis DeformationAnchors" );
}
