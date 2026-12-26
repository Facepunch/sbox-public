namespace Borealis.Features;

/// <summary>
/// Shared eligibility checks for resident mesh and overlay lists. A candidate must remain drawable on the GPU at
/// every LOD.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>LODs a resident mesh's model may have: the GPU-driven batch keeps its LOD in four bits.</summary>
	const int MaxResidentLods = 16;

	/// <summary>
	/// Draw-version changes invalidate eligibility. The resident list tracks movement separately.
	/// </summary>
	internal bool ResidentCandidate( MeshObject obj, GpuDevice device )
	{
		// A skinned model's geometry isn't in the shared pages resident draws read, rigid or not; a deformed rigid one skins
		if ( obj.Mesh is not { } model || model.IsSkinned || obj.IsSkinned || obj.MorphSource is not null ) return false;
		if ( obj.Attributes is not null || obj.AttributesFrom is not null || obj.Callbacks is not null || obj.LayerMatch != LayerMatch.None || obj.ShadowTwoSided || obj.Mirrored ) return false;
		if ( obj.Tint.a < 1 || !obj.DepthPrepass || !obj.DrawsOpaque || obj.Overlay || obj.Bloom || obj.Decal || obj.AfterUI || (obj.WantsFrameBufferCopy && NoGpuDrivenReaders) ) return false;

		// View-local preparation requests the stencil attachment.
		if ( obj.WantsStencil ) return false;
		return ResidentModel( model, obj.MaterialOverride, obj.OverrideTranslucent, device );
	}

	/// <summary>
	/// Check instanced objects against the resident model and pass requirements.
	/// </summary>
	internal bool ResidentCandidate( InstancedMeshObject obj, GpuDevice device )
	{
		if ( obj.Mesh is not { } model || model.IsSkinned || obj.LayerMatch != LayerMatch.None ) return false;
		if ( model.NeedsStencil || (model.ReadsFrameBufferCopy && NoGpuDrivenReaders) ) return false;
		return ResidentModel( model, null, false, device );
	}

	/// <summary>
	/// Every LOD must fit the GPU representation and contain only supported opaque draws.
	/// </summary>
	bool ResidentModel( RenderMesh model, GpuMaterial materialOverride, bool overrideTranslucent, GpuDevice device )
	{
		if ( !UseMeshMaterials || model.LodCount > MaxResidentLods || model.SwitchDistances.Length > Gpu.GpuContext.ResidentMeshes.MaxSwitchDistances ) return false;
		if ( depthOnlyMaterial is not null && !device.TakesResident( depthOnlyMaterial ) ) return false;

		if ( materialOverride is not null && !device.TakesResident( materialOverride ) ) return false;
		for ( int lod = 0; lod < model.LodCount; lod++ )
		{
			if ( materialOverride is not null ? overrideTranslucent : model.BlendForLod( lod ) != MeshBlend.Opaque ) return false;
			foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
			{
				if ( draw.Translucent ) return false;
				if ( materialOverride is null && (draw.Material is not { } material || !device.TakesResident( material )) ) return false;
			}
		}

		return true;
	}

	/// <summary>
	/// The overlay sort key uses a single LOD. Overlay eligibility is independent of blend and depth prepass flags.
	/// </summary>
	internal bool ResidentOverlayCandidate( MeshObject obj, GpuDevice device )
	{
		if ( obj.LayerMatch != LayerMatch.StaticOverlay || obj.Mesh is not { } model || model.IsSkinned || obj.IsSkinned || obj.MorphSource is not null ) return false;
		if ( obj.Attributes is not null || obj.AttributesFrom is not null || obj.Callbacks is not null || obj.WantsFrameBufferCopy || obj.WantsStencil || obj.Mirrored ) return false;
		if ( !UseMeshMaterials || model.LodCount != 1 ) return false;

		if ( obj.MaterialOverride is { } materialOverride ) return device.TakesOverlay( materialOverride );
		foreach ( ref readonly var draw in model.DrawsForLod( 0 ) )
		{
			if ( draw.Material is not { } material || !device.TakesOverlay( material ) ) return false;
		}

		return true;
	}

	/// <summary>
	/// An overlay that always draws after its GPU-driven render order can stay view-local without blocking resident
	/// neighbours.
	/// </summary>
	internal bool OverlayDrawnAfter( MeshObject obj, GpuDevice device )
	{
		if ( obj.LayerMatch != LayerMatch.StaticOverlay || obj.Mesh is not { } model || obj.AttributesFrom is not null || obj.Callbacks is not null ) return false;
		if ( obj.Attributes is not null || model.IsSkinned || obj.IsSkinned || obj.MorphSource is not null || obj.WantsFrameBufferCopy || obj.Mirrored ) return true;

		if ( obj.MaterialOverride is { } materialOverride ) return !device.TakesOverlay( materialOverride );
		for ( int lod = 0; lod < model.LodCount; lod++ )
		{
			foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
			{
				if ( draw.Material is not { } material || device.TakesOverlay( material ) ) return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Use the same ordering for resident and view-local overlays.
	/// </summary>
	internal static ulong ResidentOverlayKey( MeshObject obj, ShaderParameters probe, int index )
	{
		var batchKey = OpaqueKey( obj.Mesh, 0, obj.MaterialOverride, obj.Attributes, obj.LightmapAttributes, probe );
		return RenderOrderKey( obj.RenderOrder, batchKey, index );
	}

	/// <summary>A resident mesh's light probe attributes in main views, as <see cref="Classify"/> picks them; null for none.</summary>
	internal static ShaderParameters ResidentProbe( MeshObject obj, List<LightProbeVolume> volumes, long volumesKey, Vector3 center, Vector3 extents )
	{
		if ( !obj.NeedsLightProbe || volumes.Count == 0 ) return null;
		var probe = ProbeFor( obj, volumes, volumesKey, center, extents, 0 );
		return probe >= 0 ? volumes[probe].RequestAttributes() : null;
	}
}
