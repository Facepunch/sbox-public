namespace Sandbox;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Maintains GPU data for all <see cref="IndirectLightVolume"/> instances in a scene.
/// Collects, sorts, and uploads volume parameters to the renderer.
/// </summary>

sealed class DDGIVolumeSystem : GameObjectSystem<DDGIVolumeSystem>
{
	private GpuBuffer<IndirectLightVolume.DDGIVolumeGpuData> GpuBuffer;
	private bool _dirty = true;
	private int _textureIndices;

	public DDGIVolumeSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, UpdateVolumes, "UpdateDDGIVolumes" );
	}

	public override void Dispose()
	{
		ReleaseBuffer();

		Scene?.RenderAttributes?.Set( "DDGI_VolumeCount", 0 );
		Scene?.RenderAttributes?.Set( "DDGI_Enabled", 0 );
		Scene?.RenderAttributes?.Set( "DDGI_Volumes", (GpuBuffer)null );

		base.Dispose();
	}

	internal void MarkDirty()
	{
		_dirty = true;
	}

	private void UpdateVolumes()
	{
		using var _ = PerformanceStats.Timings.Render.Scope();

		if ( !Graphics.IsAvailable )
			return;

		if ( Scene?.RenderAttributes is null )
			return;

		var textureIndices = new HashCode();

		// Bindless use does not go through an ordinary material texture binding.
		foreach ( var volume in Scene.Query<IndirectLightVolume>() )
		{
			if ( volume is not { Active: true, Enabled: true } )
				continue;

			volume.IrradianceTexture?.MarkUsed();
			volume.DistanceTexture?.MarkUsed();
			volume.RelocationTexture?.MarkUsed();

			textureIndices.Add( volume.IrradianceTexture?.Index ?? 0 );
			textureIndices.Add( volume.DistanceTexture?.Index ?? 0 );
			textureIndices.Add( volume.RelocationTexture?.Index ?? 0 );
		}

		// A texture reloaded in place, as a new bake's files are hotloaded, moves to another bindless index
		var indices = textureIndices.ToHashCode();
		if ( !_dirty && indices == _textureIndices )
			return;

		_dirty = false;
		_textureIndices = indices;

		var orderedVolumes = Scene
			.GetAll<IndirectLightVolume>()
			.Where( volume => volume is { Active: true } )
			.OrderBy( volume => volume.Bounds.Volume );

		var volumeData = new List<IndirectLightVolume.DDGIVolumeGpuData>();
		foreach ( var volume in orderedVolumes )
		{
			volume.GpuIndex = -1;
			if ( volume.Enabled && volume.BuildData( out var data ) )
			{
				volume.GpuIndex = volumeData.Count;
				volumeData.Add( data );
			}
		}

		if ( volumeData.Count > 0 )
		{
			EnsureBufferCapacity( volumeData.Count );
			GpuBuffer.SetData( volumeData );
			Scene.RenderAttributes.Set( "DDGI_VolumeCount", volumeData.Count );
			Scene.RenderAttributes.Set( "DDGI_Enabled", 1 ); // Specialization constant: pixel shaders leave DDGI out when 0
			Scene.RenderAttributes.Set( "DDGI_Volumes", GpuBuffer );
			return;
		}

		// No valid volumes: DDGI off. The buffer stays until the system goes: cameras keep the scene's attributes they merged
		// (a value cleared here isn't cleared there), so a buffer freed now would still be bound by their views
		Scene.RenderAttributes.Set( "DDGI_VolumeCount", 0 );
		Scene.RenderAttributes.Set( "DDGI_Enabled", 0 );
	}

	private void EnsureBufferCapacity( int count )
	{
		if ( GpuBuffer is not null && GpuBuffer.ElementCount >= count )
			return;

		ReleaseBuffer();
		GpuBuffer = new GpuBuffer<IndirectLightVolume.DDGIVolumeGpuData>( Math.Max( count, 1 ), debugName: "DDGI_Volumes" );
	}

	private void ReleaseBuffer()
	{
		GpuBuffer?.Dispose();
		GpuBuffer = null;
	}
}
