using Borealis.Culling;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace Borealis.Backend;

/// <summary>
/// A zero count selects a direct draw. Culler instance runs use a zero base vertex and apply the draw's base vertex
/// through the vertex buffer offset.
/// </summary>
internal readonly record struct IndirectDraws( BufferHandle Arguments, long Offset, int Count, BackendBuffer InstanceIds = null, BufferHandle CountBuffer = default, long CountOffset = 0, bool BaseVertexInBuffer = false )
{
	/// <summary>Bytes between one draw's arguments and the next (<c>VkDrawIndexedIndirectCommand</c>).</summary>
	public static readonly int Stride = System.Runtime.CompilerServices.Unsafe.SizeOf<GpuBuffer.IndirectDrawIndexedArguments>();
}

/// <summary>
/// Each fragment's first instance indexes the aggregate's transform relative to the start of its instance ID stream.
/// </summary>
internal sealed partial class BackendContext
{
	public override bool DrawModelFragments( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, GpuBuffer args, int firstArg, int count, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, int textureSize = TextureSizes.All )
	{
		if ( count <= 0 || args?.Resource is not BackendBuffer arguments ) return false;
		device.AskTextures( material, textureSize );
		var indirect = new IndirectDraws( arguments.Handle, (long)firstArg * IndirectDraws.Stride, count );
		return Draw( material, shaderMode, mesh, draw, firstInstance, 1, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
	}

	/// <summary>
	/// Draw the instances that survived <paramref name="phase"/> using the culler's indirect arguments and compacted
	/// instance IDs.
	/// </summary>
	public override bool DrawModelCulled( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, OcclusionPhase phase, int firstInstance, int argsIndex, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool skinned = false, int textureSize = TextureSizes.All )
	{
		if ( Occlusion is not { } culler || culler.Args?.Resource is not BackendBuffer arguments || culler.CulledIds?.Resource is not BackendBuffer ids ) return false;
		device.AskTextures( material, textureSize );
		var indirect = new IndirectDraws( arguments.Handle, (long)(culler.ArgOffset( phase ) + argsIndex) * IndirectDraws.Stride, 1, ids, BaseVertexInBuffer: true );
		return Draw( material, shaderMode, mesh, draw, culler.IdOffset( phase ) + firstInstance, 1, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
	}

	/// <summary>Draw the surviving fragments. Without compaction, hidden fragments have zero instances.</summary>
	public override bool DrawModelFragmentsCulled( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, OcclusionPhase phase, int firstInstance, int cullArg, int count, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, int textureSize = TextureSizes.All )
	{
		if ( count <= 0 || Occlusion is not { } culler || culler.Args?.Resource is not BackendBuffer arguments ) return false;
		device.AskTextures( material, textureSize );
		var offset = (long)culler.FragmentArgs( phase, cullArg, count ) * IndirectDraws.Stride;
		var indirect = culler.CompactFragments
			? new IndirectDraws( arguments.Handle, offset, count, CountBuffer: arguments.Handle, CountOffset: (long)culler.FragmentCountArg( phase, cullArg, count ) * IndirectDraws.Stride )
			: new IndirectDraws( arguments.Handle, offset, count );
		return Draw( material, shaderMode, mesh, draw, firstInstance, 1, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
	}

	void RecordDraw( CommandList list, in DrawGeometry geometry, BackendBuffer instanceIds, in RenderMesh.Draw draw, int firstInstance, int instances, in IndirectDraws indirect, object what )
	{
		if ( BackendDevice.DrawMarkers ) list.Marker( $"{BackendDevice.DrawMarkerName( what )} indices {draw.IndexCount} from {draw.StartIndex}, instances {instances}, indirect {indirect.Count}, vertex buffer {device.Gpu.SizeOf( geometry.Vertices )}B stride {geometry.Layout?.Stride} from {geometry.VertexOffset}, base {geometry.BaseVertex}, index buffer {device.Gpu.SizeOf( geometry.Indices )}B from {geometry.IndexOffset} {geometry.IndexFormat}" );
		list.SetVertexBuffer( 0, geometry.Vertices, geometry.VertexOffset + (indirect.BaseVertexInBuffer ? (long)geometry.BaseVertex * geometry.Layout.Stride : 0) );
		list.SetVertexBuffer( 1, instanceIds.Handle, firstInstance * 4L );
		list.SetVertexBuffer( 2, device.Defaults.VertexDefaults );
		BindVertexIds( list );
		list.SetIndexBuffer( geometry.Indices, geometry.IndexFormat, geometry.IndexOffset );

		list.FlipFrontFace = Mirrored;
		if ( indirect.Count == 0 ) list.DrawIndexed( draw.IndexCount, instances, draw.StartIndex, geometry.BaseVertex );
		else if ( indirect.CountBuffer.IsValid ) list.DrawIndexedIndirectCount( indirect.Arguments, indirect.Offset, indirect.CountBuffer, indirect.CountOffset, indirect.Count, IndirectDraws.Stride );
		else list.DrawIndexedIndirect( indirect.Arguments, indirect.Offset, indirect.Count, IndirectDraws.Stride );
		list.FlipFrontFace = false;
	}
}
