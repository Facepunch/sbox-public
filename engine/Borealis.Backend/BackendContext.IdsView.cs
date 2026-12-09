using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>Visualize the prepass ID at each pixel by triangle, instance or draw.</summary>
internal sealed partial class BackendContext
{
	/// <summary><c>borealis_ids_view_cs</c>'s <c>BorealisIdsView_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct IdsViewConstants
	{
		public uint Width, Height, OffsetX, OffsetY;

		public uint Mode, Pad0, Pad1, Pad2;
	}

	ShaderAttributes idsViewAttributes;
	byte[] idsViewConstants;

	/// <inheritdoc/>
	internal override IdsViewResult ResolveIdsView( object view, GpuTexture target, Rect viewport, IdsView mode )
	{
		if ( recording is null || target is not BackendTexture output || mode == IdsView.None ) return IdsViewResult.NoIds;

		if ( device.IdsViewShader is not { } shader || device.ExistingVisibility( view ) is not { } visibility || visibility.ClearedFrame != device.GpuDrivenFrame
			|| visibility.IdsFrame != device.GpuDrivenFrame || !visibility.IdsReady || !visibility.Whole || !Gpu.IsAlive( visibility.Ids ) )
			return IdsViewResult.NoIds;

		// Instance and draw modes need the instance record stored in the second ID word.
		if ( mode != IdsView.Triangles && Gpu.InfoOf( visibility.Ids ).Format != Format.RG32Uint ) return IdsViewResult.NoInstances;

		var r = recording;
		var timer = device.PassTimer;
		var scope = timer?.Begin( r.List, "Ids view", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "Ids view" );

		Barrier( output, ImageLayout.General );
		r.List.Barrier( PipelineStage.ColorTargetOutput | PipelineStage.ComputeShader | PipelineStage.Transfer, MemoryAccess.ColorTargetWrite | MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead );

		var (width, height) = ((int)viewport.Width, (int)viewport.Height);
		idsViewConstants ??= new byte[Marshal.SizeOf<IdsViewConstants>()];
		MemoryMarshal.Write( idsViewConstants, new IdsViewConstants
		{
			Width = (uint)width,
			Height = (uint)height,
			OffsetX = (uint)Math.Max( (int)viewport.Left, 0 ),
			OffsetY = (uint)Math.Max( (int)viewport.Top, 0 ),
			Mode = (uint)mode,
		} );

		cullDrawer ??= new ShaderDrawer( device );
		var attributes = idsViewAttributes ??= new ShaderAttributes();
		attributes.Clear();
		attributes.Set( "BorealisIds", visibility.Ids );
		attributes.Set( "BorealisIdsViewOut", output.Handle );
		attributes.SetCombo( "D_MSAA", visibility.Samples > 1 ? 1 : 0 );
		attributes.SetData( "BorealisIdsView_t", idsViewConstants );
		cullDrawer.Dispatch( r.List, shader, attributes, width, height, 1 );

		r.List.Marker( "end Ids view" );
		timer?.End( r.List, scope );
		return IdsViewResult.Drawn;
	}
}
