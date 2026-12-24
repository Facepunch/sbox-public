using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>Resolve normals and object motion from the depth prepass's visibility IDs.</summary>
internal sealed partial class BackendContext
{
	/// <summary><c>borealis_ids_normals_cs</c>'s <c>BorealisIdsNormals_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct IdsNormalsConstants
	{
		/// <summary>The viewport's size and its corner in the ids and depth targets.</summary>
		public uint Width, Height, OffsetX, OffsetY;

		/// <summary>
		/// Corner run slot (uint.MaxValue if absent), call table capacity, and whether this frame has owner depth.
		/// </summary>
		public uint Corners, Calls, Owner, Pad1;

		/// <summary>The depth range the view draws into, and sample 0's place in its pixel.</summary>
		public System.Numerics.Vector4 Sample;

		/// <summary>Clip to world, a row per world coordinate.</summary>
		public System.Numerics.Vector4 WorldX, WorldY, WorldZ, WorldW;

		/// <summary><c>D_IDS_OWNER</c>: the call whose ids' depth it records (frame chunk slot, first instance record, how many).</summary>
		public uint CallSlot, CallFirst, CallInstances, Pad2;
	}

	ShaderAttributes idsNormalsAttributes;
	byte[] idsNormalsConstants, idsNormalsTables;

	/// <inheritdoc/>
	internal override bool IdsNormalsReady( object view ) => device.ResolvesIds && device.ExistingVisibility( view ) is { } visibility && IdsNormalsReady( visibility );

	/// <inheritdoc/>
	internal override void WantObjectMotion( object view ) => device.WantObjectMotion();

	// A nested view can lose its ID targets after its clear.
	bool IdsNormalsReady( BackendDevice.VisibilityView visibility ) => visibility.ClearedFrame == device.GpuDrivenFrame && visibility.Resolves && visibility.IdsReady && visibility.IdsCalls.IsValid && Gpu.IsAlive( visibility.Ids ) && Gpu.IsAlive( visibility.IdsCalls );

	/// <summary>Vulkan's standard sample 0 location matches the sample used for both the ID and the depth.</summary>
	internal static System.Numerics.Vector2 FirstSample( int samples ) => samples switch
	{
		2 => new( 0.75f, 0.75f ),
		4 => new( 0.375f, 0.125f ),
		8 => new( 0.5625f, 0.3125f ),
		16 => new( 0.5625f, 0.5625f ),
		_ => new( 0.5f, 0.5f ),
	};

	/// <inheritdoc/>
	internal override bool ResolveIdsNormals( object view, GpuTexture depth, GpuTexture target, GpuTexture motion, GpuBuffer previousTransforms, in System.Numerics.Matrix4x4 worldToClip, Rect viewport, float minZ, float maxZ )
	{
		if ( recording is null || depth is not BackendTexture depthTexture ) return false;
		var output = target as BackendTexture;
		var motionOutput = motion as BackendTexture;
		var previous = previousTransforms?.Resource as BackendBuffer;
		if ( motionOutput is not null && previous is null ) motionOutput = null;
		if ( output is null && motionOutput is null ) return false;
		// With no GPU-driven draws to resize the view, its ids can still match the previous frame's depth target.
		if ( !device.ResolvesIds || device.ExistingVisibility( view ) is not { } visibility || !IdsNormalsReady( visibility )
			|| visibility.Width != depthTexture.Width || visibility.Height != depthTexture.Height || visibility.Samples != depthTexture.Samples )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			return false;
		}

		// Pixels without matching owner depth use camera motion. Write zeros here because the layer clears motion
		// only if the resolve fails.
		if ( motionOutput is not null && (!visibility.Motion || visibility.OwnerFrame != device.GpuDrivenFrame || !visibility.OwnerDepth.IsValid) )
		{
			if ( output is not null ) ClearTexture( motionOutput, Color.Transparent );
			motionOutput = null;
		}

		if ( output is null && motionOutput is null )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			return false;
		}

		if ( device.IdsNormalsShader is not { } shader || !System.Numerics.Matrix4x4.Invert( worldToClip, out var clipToWorld ) ) return false;

		var r = recording;
		var tables = device.GpuDrivenTables;
		var slots = tables.Slots;
		var corners = device.MeshletStore?.CornerSlotCovering( tables.DrawRecords ) ?? -1;
		var timer = device.PassTimer;
		var (name, end) = output is null ? ("Ids object motion", "end Ids object motion") : motionOutput is null ? ("Ids normals", "end Ids normals") : ("Ids normals and motion", "end Ids normals and motion");
		var scope = timer?.Begin( r.List, name, PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( name );

		// The depth and the output in their layouts, then the ids (left readable by the last call's mark) and the calls' table
		// (written by transfers) after their writers
		Barrier( depthTexture, ImageLayout.ShaderRead );
		if ( output is not null ) Barrier( output, ImageLayout.General );
		if ( motionOutput is not null ) Barrier( motionOutput, ImageLayout.General );
		r.List.Barrier( PipelineStage.ColorTargetOutput | PipelineStage.ComputeShader | PipelineStage.Transfer, MemoryAccess.ColorTargetWrite | MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead );

		var (width, height) = ((int)viewport.Width, (int)viewport.Height);
		var first = FirstSample( visibility.Samples );
		var m = clipToWorld;
		idsNormalsConstants ??= new byte[Marshal.SizeOf<IdsNormalsConstants>()];
		MemoryMarshal.Write( idsNormalsConstants, new IdsNormalsConstants
		{
			Width = (uint)width,
			Height = (uint)height,
			OffsetX = (uint)Math.Max( (int)viewport.Left, 0 ),
			OffsetY = (uint)Math.Max( (int)viewport.Top, 0 ),
			Corners = corners >= 0 ? (uint)corners : uint.MaxValue,
			// Parallel recording can reach the resolve before the prepass counts its calls. Unused table entries are
			// zero.
			Calls = BackendDevice.VisibilityView.MaxIdsCalls,
			Owner = motionOutput is not null ? 1u : 0u,
			Sample = new System.Numerics.Vector4( minZ, maxZ, first.X, first.Y ),
			WorldX = new System.Numerics.Vector4( m.M11, m.M21, m.M31, m.M41 ),
			WorldY = new System.Numerics.Vector4( m.M12, m.M22, m.M32, m.M42 ),
			WorldZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
			WorldW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
		} );

		cullDrawer ??= new ShaderDrawer( device );
		var attributes = idsNormalsAttributes ??= new ShaderAttributes();
		attributes.Clear();
		attributes.Set( "BorealisIds", visibility.Ids );
		attributes.Set( "BorealisIdsDepth", depthTexture.Handle );
		attributes.Set( "BorealisIdsCalls", visibility.IdsCalls );
		if ( output is not null ) attributes.Set( "BorealisIdsNormalsOut", output.Handle );
		if ( motionOutput is not null )
		{
			attributes.Set( "BorealisObjectMotionOut", motionOutput.Handle );
			attributes.Set( "BorealisPrevTransformBuffer", previous.Handle );
			attributes.Set( "BorealisIdsOwner", visibility.OwnerDepth );
		}

		attributes.Set( "g_TransformBuffer", LentInstances.Transforms );
		attributes.SetCombo( "D_MSAA", visibility.Samples > 1 ? 1 : 0 );
		attributes.SetCombo( "D_IDS_NORMALS", output is null ? 0 : 1 );
		attributes.SetCombo( "D_OBJECT_MOTION", motionOutput is null ? 0 : 1 );
		attributes.SetCombo( "D_IDS_OWNER", 0 );
		attributes.SetData( "BorealisIdsNormals_t", idsNormalsConstants );
		idsNormalsTables ??= new byte[Marshal.SizeOf<GpuDrivenConstants>()];
		MemoryMarshal.Write( idsNormalsTables, new GpuDrivenConstants { Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, Lighting = (uint)slots.Lighting } );
		attributes.SetData( "BorealisGpuDriven_t", idsNormalsTables );
		// A variant without compute bytecode dispatches nothing: the layer clears what it asked for, as for no ids
		if ( FailIdsResolve || !cullDrawer.Dispatch( r.List, shader, attributes, width, height, 1 ) )
		{
			System.Threading.Interlocked.Increment( ref device.IdsNormalsSkipped );
			r.List.Marker( end );
			timer?.End( r.List, scope );
			return false;
		}

		if ( output is not null ) System.Threading.Interlocked.Increment( ref device.IdsNormalsResolved );
		if ( motionOutput is not null ) System.Threading.Interlocked.Increment( ref device.ObjectMotionResolved );

		r.List.Marker( end );
		timer?.End( r.List, scope );
		return true;
	}

	/// <summary>For the tests: the resolve dispatches nothing, as a variant without compute bytecode doesn't.</summary>
	internal static bool FailIdsResolve { get; set; }

	/// <summary>For the tests: calls write no owner depth, as one that can't does.</summary>
	internal static bool SkipOwnerDepth { get; set; }

	ShaderAttributes ownerAttributes;
	byte[] ownerConstants;

	/// <summary>
	/// Capture sample 0 depth for pixels owned by this prepass call. Pixels without a capture keep their cleared value
	/// and use camera motion.
	/// </summary>
	void RecordOwnerDepth( BackendDevice.VisibilityView visibility, BackendTexture depthTexture )
	{
		if ( visibility.OwnerFrame != device.GpuDrivenFrame ) return;
		var call = idsCall;
		if ( call.Instances == 0 || device.IdsNormalsShader is not { } shader || depthTexture is null || depthTexture.IsArray || depthTexture.IsCube || bound.DepthSlice != 0
			|| depthTexture.Width != visibility.Width || depthTexture.Height != visibility.Height || !visibility.OwnerDepth.IsValid || !visibility.IdsCalls.IsValid || SkipOwnerDepth )
			return;

		var r = recording;
		var timer = device.PassTimer;
		var scope = timer?.Begin( r.List, "Ids owner depth", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "Ids owner depth" );
		r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, ImageLayout.ColorTarget, ImageLayout.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
		Transition( depthTexture, ImageLayout.ShaderRead );
		// After the earlier calls' writes of it, and the last frame's resolve's reads
		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite | MemoryAccess.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite );

		ownerConstants ??= new byte[Marshal.SizeOf<IdsNormalsConstants>()];
		MemoryMarshal.Write( ownerConstants, new IdsNormalsConstants
		{
			Width = (uint)visibility.Width,
			Height = (uint)visibility.Height,
			Corners = uint.MaxValue,
			Calls = BackendDevice.VisibilityView.MaxIdsCalls,
			CallSlot = call.Slot,
			CallFirst = call.First,
			CallInstances = call.Instances,
		} );

		cullDrawer ??= new ShaderDrawer( device );
		var attributes = ownerAttributes ??= new ShaderAttributes();
		attributes.Clear();
		attributes.Set( "BorealisIds", visibility.Ids );
		attributes.Set( "BorealisIdsDepth", depthTexture.Handle );
		attributes.Set( "BorealisIdsCalls", visibility.IdsCalls );
		attributes.Set( "BorealisIdsOwner", visibility.OwnerDepth );
		attributes.Set( "g_TransformBuffer", LentInstances.Transforms );
		attributes.SetCombo( "D_MSAA", visibility.Samples > 1 ? 1 : 0 );
		attributes.SetCombo( "D_IDS_NORMALS", 0 );
		attributes.SetCombo( "D_OBJECT_MOTION", 0 );
		attributes.SetCombo( "D_IDS_OWNER", 1 );
		attributes.SetData( "BorealisIdsNormals_t", ownerConstants );
		idsNormalsTables ??= new byte[Marshal.SizeOf<GpuDrivenConstants>()];
		var slots = device.GpuDrivenTables.Slots;
		MemoryMarshal.Write( idsNormalsTables, new GpuDrivenConstants { Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, Lighting = (uint)slots.Lighting } );
		attributes.SetData( "BorealisGpuDriven_t", idsNormalsTables );
		cullDrawer.Dispatch( r.List, shader, attributes, visibility.Width, visibility.Height, 1 );

		// The owner depth for the resolve and the next call; the ids and depth back as the call left them
		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, ImageLayout.ShaderRead, ImageLayout.ColorTarget, PipelineStage.ComputeShader, MemoryAccess.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite | MemoryAccess.ColorTargetRead ) );
		Transition( depthTexture, ImageLayout.DepthTarget );
		r.List.Marker( "end Ids owner depth" );
		timer?.End( r.List, scope );
	}
}
