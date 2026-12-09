using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;
using System.Runtime.CompilerServices;

namespace BorealisVulkanTests;

/// <summary>
/// Every sample of a frame (multisampled or not), as a test reads it: its depth, its visibility id (both words, zeros without a
/// target) and its colour's red and green, by a small compute module the test content holds (written to a folder of its
/// own and added to the device's content the first time). Resolved colour and the depth chain's sample 0 can't tell which
/// samples a surface covers; this can.
/// </summary>
internal static class SampleReadback
{
	/// <summary>One sample: its depth, its id's two words and its colour's red and green.</summary>
	internal readonly record struct Sample( float Depth, uint IdX, uint IdY, float R, float G );

	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		DynamicCombo( D_IDS, 0..1, Sys( ALL ) );
		DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );
		#if D_MSAA
			Texture2DMS<float> g_tSampleDepth < Attribute( "SampleDepth" ); >;
			Texture2DMS<float4> g_tSampleColour < Attribute( "SampleColour" ); >;
			#if D_IDS
				[format( "unknown" )] Texture2DMS<uint2> g_tSampleIds < Attribute( "SampleIds" ); >;
			#endif
			#define LOAD( t, s ) t.Load( vAt, s )
		#else
			Texture2D<float> g_tSampleDepth < Attribute( "SampleDepth" ); >;
			Texture2D<float4> g_tSampleColour < Attribute( "SampleColour" ); >;
			#if D_IDS
				[format( "unknown" )] Texture2D<uint2> g_tSampleIds < Attribute( "SampleIds" ); >;
			#endif
			#define LOAD( t, s ) t.Load( int3( vAt, 0 ) )
		#endif
		RWByteAddressBuffer g_SampleOutput < Attribute( "SampleOutput" ); >;
		cbuffer SampleReadback_t
		{
			uint g_nSampleWidth;
			uint g_nSampleHeight;
			uint g_nSampleCount;
			uint g_nSamplePad;
		};
		[numthreads( 8, 8, 1 )]
		[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
		{
			if ( vThreadId.x >= g_nSampleWidth || vThreadId.y >= g_nSampleHeight )
				return;
			int2 vAt = int2( vThreadId.xy );
			for ( uint s = 0; s < g_nSampleCount; s++ )
			{
				uint2 vId = 0;
				#if D_IDS
					vId = LOAD( g_tSampleIds, s );
				#endif
				float4 vColour = LOAD( g_tSampleColour, s );
				uint nAt = ( ( vThreadId.y * g_nSampleWidth + vThreadId.x ) * g_nSampleCount + s ) * 16;
				g_SampleOutput.Store4( nAt, uint4( asuint( LOAD( g_tSampleDepth, s ) ), vId.x, vId.y, f32tof16( vColour.r ) | ( f32tof16( vColour.g ) << 16 ) ) );
			}
		}
		#endif
		""";

	static readonly ConditionalWeakTable<BackendDevice, object> Added = new();
	static string folder;

	/// <summary>
	/// <paramref name="target"/>'s samples after a frame, and those of <paramref name="ids"/> (the view's visibility ids, left
	/// readable by its last mark) when it's given: <c>[(y * width + x) * samples + sample]</c>.
	/// </summary>
	internal static Sample[] Read( BackendDevice backend, ViewTarget target, TextureHandle ids, int width, int height, int samples )
	{
		if ( folder is null )
		{
			folder = Path.Combine( Path.GetTempPath(), $"borealis-sample-readback-{Environment.ProcessId}" );
			Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
			File.WriteAllText( Path.Combine( folder, "shaders", "borealis_test_samples_cs.shader" ), Module );
		}

		if ( !Added.TryGetValue( backend, out _ ) )
		{
			backend.Content.Add( folder );
			Added.Add( backend, new object() );
		}

		var shader = backend.Shaders.Load( "shaders/borealis_test_samples_cs.shader" );
		Assert.IsNotNull( shader, "the sample readback module loads" );

		var gpu = backend.Gpu;
		var bytes = (long)width * height * samples * 16;
		var output = gpu.CreateBuffer( new BufferInfo { Size = bytes, Usage = BufferUsage.Storage, Name = "Sample readback" } );
		var readback = gpu.CreateBuffer( new BufferInfo { Size = bytes, Memory = MemoryLocation.Readback, Name = "Sample readback (host)" } );
		var (depth, depthLayout) = BackendDevice.Unwrap( target.Depth );
		var (colour, colourLayout) = BackendDevice.Unwrap( target.Color );

		var list = gpu.BeginCommandList( QueueType.Graphics, "Sample readback" );
		list.Barrier( TextureBarrier.Transition( depth, depthLayout, ImageLayout.ShaderRead, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
		list.Barrier( TextureBarrier.Transition( colour, colourLayout, ImageLayout.ShaderRead, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
		list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead );

		var constants = new byte[16];
		BitConverter.TryWriteBytes( constants.AsSpan( 0 ), (uint)width );
		BitConverter.TryWriteBytes( constants.AsSpan( 4 ), (uint)height );
		BitConverter.TryWriteBytes( constants.AsSpan( 8 ), (uint)samples );
		var attributes = new ShaderAttributes();
		attributes.Set( "SampleDepth", depth );
		attributes.Set( "SampleColour", colour );
		if ( ids.IsValid ) attributes.Set( "SampleIds", ids );
		attributes.Set( "SampleOutput", output );
		attributes.SetCombo( "D_IDS", ids.IsValid ? 1 : 0 );
		attributes.SetCombo( "D_MSAA", samples > 1 ? 1 : 0 );
		attributes.SetData( "SampleReadback_t", constants );
		using var drawer = new ShaderDrawer( backend );
		Assert.IsTrue( drawer.Dispatch( list, shader, attributes, width, height, 1 ), "the sample readback dispatches" );

		list.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
		list.CopyBuffer( output, 0, readback, 0, bytes );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		gpu.Wait( gpu.Submit( list ) );
		BackendDevice.SetLayout( target.Depth, ImageLayout.ShaderRead );
		BackendDevice.SetLayout( target.Color, ImageLayout.ShaderRead );

		var data = gpu.Map( readback ).ToArray();
		gpu.Destroy( output );
		gpu.Destroy( readback );
		var result = new Sample[width * height * samples];
		for ( int i = 0; i < result.Length; i++ )
		{
			var at = i * 16;
			var packed = BitConverter.ToUInt32( data, at + 12 );
			result[i] = new Sample( BitConverter.ToSingle( data, at ), BitConverter.ToUInt32( data, at + 4 ), BitConverter.ToUInt32( data, at + 8 ),
				(float)BitConverter.UInt16BitsToHalf( (ushort)(packed & 0xffff) ), (float)BitConverter.UInt16BitsToHalf( (ushort)(packed >> 16) ) );
		}

		return result;
	}
}

/// <summary>An opaque custom object drawing a mesh at its transform, in the prepass and forward, the CPU-driven way: no ids.</summary>
internal sealed class DepthBox( RenderMesh mesh ) : CustomObject
{
	internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }

	internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
	{
		var draw = mesh.Draws[0];
		foreach ( var each in run ) context.DrawModel( draw.Material, layer.ShaderMode, mesh, draw, each.FirstInstance, 1, stripPixelShader: layer.Depth );
	}
}
