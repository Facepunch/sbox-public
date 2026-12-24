namespace Borealis.Features;

/// <summary>
/// A worker estimates texture sizes for visible GPU-culled aggregates and resident meshes at the CPU-selected LOD.
/// The main thread snapshots the view and consumes completed results without waiting.
/// </summary>
internal sealed partial class AggregateRenderFeature
{
	internal const int SizeEveryFrames = 8;

	AggregateSizes sizes;
	int sizedGeneration = -1;

	// Count this camera's main-view frames. Other render systems advance the shared transform generation between them.
	int framesUnsized = int.MaxValue;

	/// <summary>Worker sizing state, for tests.</summary>
	internal AggregateSizes Sizes => sizes;

	/// <summary>
	/// Schedule main-view sizing and return the mip request for the batch while the worker supplies its own estimates.
	/// </summary>
	int GpuCulledSize( ViewPass pass, RenderWorld world, List<int> visible, ResidentList resident )
	{
		var device = RenderHost.Current?.Device;
		if ( WorkerSize( device ) != 0 ) return TextureSizes.All;

		// Capture views make no streaming requests.
		if ( !pass.IsShadow && !pass.Root.Capture && ReferenceEquals( pass.View, pass.Root ) && sizedGeneration != argGeneration )
		{
			sizedGeneration = argGeneration;
			if ( sizes.TakeFailure() is { } failure )
				device.Warn( $"Borealis aggregate texture sizing failed: {failure}" );
			if ( framesUnsized < int.MaxValue ) framesUnsized++;
			if ( framesUnsized >= SizeEveryFrames && !sizes.Running )
			{
				framesUnsized = 0;
				var meshes = resident is not null && (resident.MeshGroups.Count > 0 || resident.Overlays.Count > 0) && Meshes is not null ? pass.Visible( Meshes ) : null;
				sizes.Start( world, pass, visible, meshes, resident?.Holds, pass.ResidentHolds is not null ? resident : null );
			}
		}

		return 0;
	}

	/// <summary>Register the sizing worker on first use. Devices without streaming request all mips.</summary>
	int WorkerSize( GpuDevice device )
	{
		if ( device is not { StreamsTextures: true } ) return TextureSizes.All;
		if ( sizes is null )
		{
			sizes = new AggregateSizes();
			device.AddTextureSizes( sizes );
		}

		return 0;
	}
}

/// <summary>
/// Runs one sizing job at a time and publishes each result once to the streaming device.
/// </summary>
internal sealed class AggregateSizes : ITextureSizeSource, System.Threading.IThreadPoolWorkItem
{
	readonly object gate = new();
	AggregateObject[] aggregates = [];
	Vector3[] centers = [], extents = [];
	int count;
	MeshObject[] meshes = [];
	Vector3[] meshCenters = [], meshExtents = [];
	int meshCount;
	RenderMesh[] instancedModels = [];
	InstancedMeshObject.Placement[] instancedPlacements = [];
	int instancedCount;
	float[] lodScale = [], lodFallback = [];

	// From these on, aggregates and meshes of a resident list the collect left out: the worker culls them as it would have
	int firstHeld, firstHeldMesh;
	float tanHalfFov, screenWidth;
	ViewFrustum frustum;
	SizeCull sizeCull;
	TextureSizes textureSizes;
	Vector3 camera;

	// Queue this instance directly to avoid allocating a task.
	volatile bool running;
	Exception failure;

	/// <summary>Report a fault once, without invoking the host from the worker.</summary>
	internal Exception TakeFailure() => System.Threading.Interlocked.Exchange( ref failure, null );

	/// <summary>Whether the worker is processing a snapshot.</summary>
	public bool Running => running;

	void System.Threading.IThreadPoolWorkItem.Execute()
	{
		try
		{
			Size();
		}
		catch ( Exception error )
		{
			Array.Clear( aggregates, 0, count );
			Array.Clear( meshes, 0, meshCount );
			Array.Clear( instancedModels, 0, instancedCount );
			Array.Clear( instancedPlacements, 0, instancedCount );
			working.Clear();
			System.Threading.Interlocked.Exchange( ref failure, error );
		}
		finally
		{
			running = false;
		}
	}

	// Written by the worker, then swapped with the answer the device takes
	List<(GpuMaterial Material, int Size)> working = new(), answer = new();
	bool fresh;

	/// <summary>Sizings completed successfully.</summary>
	public int Count { get; private set; }

	/// <summary>Sizings started so far.</summary>
	public int Started { get; private set; }

	/// <summary>
	/// Snapshot the main view on its thread. The worker culls resident objects that collection skipped.
	/// </summary>
	public void Start( RenderWorld world, ViewPass pass, List<int> visible, List<int> meshesVisible = null, bool[] holds = null, AggregateRenderFeature.ResidentList held = null )
	{
		if ( running ) return;
		Started++;

		var objects = world.Objects;
		var objectCenters = world.BoundsCenter;
		var objectExtents = world.BoundsExtents;
		var wanted = visible.Count + (held?.Batches.Count ?? 0);
		if ( aggregates.Length < wanted )
		{
			aggregates = new AggregateObject[wanted];
			centers = new Vector3[wanted];
			extents = new Vector3[wanted];
		}

		count = 0;
		foreach ( var index in visible )
		{
			if ( objects[index] is not AggregateObject { Visible: true, GameLayers: true } aggregate ) continue;
			aggregates[count] = aggregate;
			centers[count] = objectCenters[index];
			extents[count] = objectExtents[index];
			count++;
		}

		firstHeld = count;
		if ( held is not null )
		{
			foreach ( var batch in held.Batches )
			{
				var index = batch.Aggregate.IndexIn( world );
				if ( index < 0 || index >= objects.Length ) continue;
				aggregates[count] = batch.Aggregate;
				centers[count] = objectCenters[index];
				extents[count] = objectExtents[index];
				count++;
			}
		}

		meshCount = 0;
		if ( meshesVisible is not null && holds is not null )
		{
			if ( meshes.Length < meshesVisible.Count )
			{
				meshes = new MeshObject[meshesVisible.Count];
				meshCenters = new Vector3[meshesVisible.Count];
				meshExtents = new Vector3[meshesVisible.Count];
			}

			foreach ( var index in meshesVisible )
			{
				if ( index >= holds.Length || !holds[index] || objects[index] is not MeshObject mesh ) continue;
				meshes[meshCount] = mesh;
				meshCenters[meshCount] = objectCenters[index];
				meshExtents[meshCount] = objectExtents[index];
				meshCount++;
			}
		}

		instancedCount = 0;
		if ( meshesVisible is not null && holds is not null )
		{
			foreach ( var index in meshesVisible )
			{
				if ( index < holds.Length && holds[index] && objects[index] is InstancedMeshObject instance ) AddInstanced( instance );
			}
		}

		firstHeldMesh = meshCount;
		if ( held is not null )
		{
			var heldMeshes = 0;
			foreach ( var group in held.MeshGroups ) heldMeshes += group.Members.Length;
			foreach ( var order in held.Overlays )
			{
				foreach ( var group in order.Groups ) heldMeshes += group.Members.Length;
			}

			if ( meshes.Length < meshCount + heldMeshes )
			{
				Array.Resize( ref meshes, meshCount + heldMeshes );
				Array.Resize( ref meshCenters, meshCount + heldMeshes );
				Array.Resize( ref meshExtents, meshCount + heldMeshes );
			}

			foreach ( var group in held.MeshGroups ) AddHeld( world, group, objects, objectCenters, objectExtents );
			foreach ( var order in held.Overlays )
			{
				foreach ( var group in order.Groups ) AddHeld( world, group, objects, objectCenters, objectExtents );
			}
		}

		tanHalfFov = MathF.Tan( pass.Root.FieldOfView.DegreeToRadian() * 0.5f );
		screenWidth = pass.Root.Viewport.Width * pass.Root.LodScale;
		frustum = pass.View.Frustum;
		sizeCull = new SizeCull( pass.Root );
		textureSizes = new TextureSizes( pass.View, pass.Root );
		camera = pass.View.Position;
		running = true;
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( this, preferLocal: false );
	}

	void AddHeld( RenderWorld world, AggregateRenderFeature.MeshGroup group, ReadOnlySpan<RenderObject> objects, ReadOnlySpan<Vector3> objectCenters, ReadOnlySpan<Vector3> objectExtents )
	{
		foreach ( var member in group.Members )
		{
			var index = member.IndexIn( world );
			if ( index < 0 || index >= objects.Length ) continue;
			if ( member is InstancedMeshObject instance )
			{
				AddInstanced( instance );
				continue;
			}

			var mesh = (MeshObject)member;
			meshes[meshCount] = mesh;
			meshCenters[meshCount] = objectCenters[index];
			meshExtents[meshCount] = objectExtents[index];
			meshCount++;
		}
	}

	void AddInstanced( InstancedMeshObject instance )
	{
		if ( instance.Mesh is not { } model ) return;
		if ( instancedCount == instancedModels.Length )
		{
			Array.Resize( ref instancedModels, Math.Max( 8, instancedCount * 2 ) );
			Array.Resize( ref instancedPlacements, instancedModels.Length );
		}

		// Placement arrays are immutable and can be shared with the worker.
		instancedModels[instancedCount] = model;
		instancedPlacements[instancedCount++] = instance.Placed;
	}

	// On a worker: each aggregate's size as the CPU's cull works it out, the largest per material
	void Size()
	{
		working.Clear();
		for ( int a = 0; a < count; a++ )
		{
			var aggregate = aggregates[a];
			aggregates[a] = null;
			if ( a >= firstHeld && (!frustum.Intersects( centers[a], extents[a] ) || sizeCull.Culls( centers[a], extents[a] )) ) continue;
			var draws = aggregate.Mesh.DrawsForLod( 0 );
			if ( draws.Length == 0 || draws[0].Material is not { } material ) continue;

			var fragments = aggregate.Fragments;
			var fragmentCenters = aggregate.Centers;
			var fragmentExtents = aggregate.Extents;
			var fallback = textureSizes.ForObject( centers[a], extents[a] ).Fallback;
			var size = 0.0f;
			for ( int i = 0; i < fragments.Length; i++ )
			{
				if ( textureSizes.TrySizeFragment( frustum, sizeCull, fragments[i].UvDensity, fragmentCenters[i], fragmentExtents[i], camera, fallback, out var requested ) )
					size = MathF.Max( size, requested );
			}

			if ( size > 0 ) working.Add( (material, TextureSizes.Clamp( size )) );
		}

		// Size each visible mesh at the LOD the CPU would draw.
		for ( int m = 0; m < meshCount; m++ )
		{
			var mesh = meshes[m];
			meshes[m] = null;
			if ( m >= firstHeldMesh && (!frustum.Intersects( meshCenters[m], meshExtents[m] ) || sizeCull.Culls( meshCenters[m], meshExtents[m] )) ) continue;
			if ( mesh.Mesh is not { } model ) continue;

			var lod = MeshRenderFeature.ChooseLod( mesh, meshCenters[m], camera, tanHalfFov, screenWidth );
			var (scale, fallback) = textureSizes.ForObject( meshCenters[m], meshExtents[m], TextureSizes.LargestScale( mesh.Transform ) );
			foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
			{
				var material = mesh.MaterialOverride ?? draw.Material;
				var size = TextureSizes.ForDraw( draw.UvDensity, scale, fallback );
				if ( material is not null && size > 0 ) working.Add( (material, size) );
			}
		}

		// For each LOD, take the largest texture scale and fallback size across its visible placements.
		for ( int o = 0; o < instancedCount; o++ )
		{
			var model = instancedModels[o];
			var placement = instancedPlacements[o];
			instancedModels[o] = null;
			instancedPlacements[o] = null;
			var lods = model.LodCount;
			if ( lodScale.Length < lods )
			{
				lodScale = new float[lods];
				lodFallback = new float[lods];
			}

			Array.Fill( lodScale, -1.0f, 0, lods );
			Array.Clear( lodFallback, 0, lods );
			var seen = false;
			for ( int c = 0; c < placement.ClusterCenters.Length; c++ )
			{
				// Culled by cluster first, as EmitInstances culls them
				var containment = frustum.Classify( placement.ClusterCenters[c], placement.ClusterExtents[c] );
				if ( containment == Culling.Containment.Outside ) continue;

				var inside = containment == Culling.Containment.Inside;
				var end = Math.Min( (c + 1) * InstancedMeshObject.ClusterSize, placement.Centers.Length );
				for ( int i = c * InstancedMeshObject.ClusterSize; i < end; i++ )
				{
					var center = placement.Centers[i];
					var extent = placement.Extents[i];
					if ( (!inside && !frustum.Intersects( center, extent )) || sizeCull.Culls( center, extent ) ) continue;

					var lod = lods > 1 ? MeshRenderFeature.LodOf( model, center, placement.Scales[i], camera, tanHalfFov, screenWidth ) : 0;
					textureSizes.AccumulateObject( center, extent, ref lodScale[lod], ref lodFallback[lod], placement.Scales[i] );
					seen = true;
				}
			}

			if ( !seen ) continue;
			for ( int lod = 0; lod < lods; lod++ )
			{
				if ( lodScale[lod] == -1.0f && lodFallback[lod] == 0 ) continue;
				foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
				{
					var size = TextureSizes.ForDraw( draw.UvDensity, lodScale[lod], lodFallback[lod] );
					if ( draw.Material is not null && size > 0 ) working.Add( (draw.Material, size) );
				}
			}
		}

		lock ( gate )
		{
			(working, answer) = (answer, working);
			fresh = true;
			Count++;
		}
	}

	public void Take( Action<GpuMaterial, int> ask )
	{
		lock ( gate )
		{
			if ( !fresh ) return;
			fresh = false;
			foreach ( var (material, size) in answer ) ask( material, size );

			// Release material references once the streaming device consumes the answer.
			answer.Clear();
		}
	}

	/// <summary>Number of materials awaiting consumption.</summary>
	internal int Answered
	{
		get
		{
			lock ( gate ) return answer.Count;
		}
	}
}
