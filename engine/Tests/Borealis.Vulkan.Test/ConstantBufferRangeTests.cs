using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A constant buffer set with fewer bytes than the shader compiled it as is bound at the compiled size, the rest zeros:
/// a shader reading its last member reads zero, inside the descriptor's range. Only the bytes given, rounded to 16, used to
/// be bound, so the read was past the range's end (which the A10 happens to read as zeros, and GPU-assisted validation
/// doesn't flag there: the bound size is checked too).
/// </summary>
[TestClass]
public class ConstantBufferRangeTests : GpuTest
{
	protected override bool GpuAssistedValidation => true;

	const string ReadsLastMember = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		cbuffer Settings { float4 g_vFirst; float4 g_vSecond; float4 g_vLast; };
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store4( 0, asuint( g_vFirst ) );
			Output.Store4( 16, asuint( g_vLast ) );
		}
		#endif
		""";

	[TestMethod]
	[TestCategory( "Slow" )]
	public void ShortConstantBuffersBindTheirCompiledSize()
	{
		if ( !Device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed: GPU-assisted validation checks the read" );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-short-cbuffer-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_last_member_test.shader" ), ReadsLastMember );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );

			foreach ( var objects in new[] { true, false } )
			{
				using var drawer = new ShaderDrawer( backend ) { MaterialObjects = objects };
				var shader = backend.Shaders.Load( "shaders/reads_last_member_test.shader" );
				Assert.IsNotNull( shader, "the test module loads" );

				// What's bound for it: the compiled 48 bytes (three float4s), not the 16 given. The A10 reads zeros past a
				// range's end anyway, so the size is checked as well as what's read
				var stage = drawer.Variant( shader, new ShaderAttributes() ).Compute;
				var settings = drawer.Variant( shader, new ShaderAttributes() ).ResourceSpan.ToArray().Single( r => r.Kind == Borealis.Source2.Shaders.ShaderResourceKind.ConstantBuffer );
				Assert.AreEqual( 48, ShaderDrawer.ReflectedSize( stage, settings.Binding, settings.Name ) );
				Assert.AreEqual( 48, ShaderDrawer.ConstantBufferSize( stage, settings.Binding, settings.Name, 16 ), "16 given: the compiled 48 bound" );
				Assert.AreEqual( 48, ShaderDrawer.ConstantBufferSize( stage, settings.Binding, settings.Name, 4096 ), "4 KiB given: the 48 the shader reads bound, the rest not" );

				// What an immediate material object reserves in the frame's pass constants covers the cbuffer at that size, so a
				// bind that pads a short one never finds the region full (it reserved only the material constants)
				var variant = drawer.Variant( shader, new ShaderAttributes() );
				var layout = new MaterialLayout( backend.MaterialCache, variant, immediate: true );
				Assert.IsTrue( layout.ImmediateBytes >= stage.MaterialBuffer.Size + 256 + 48, $"reserves {layout.ImmediateBytes}: the material constants and their alignment, and the cbuffer" );

				var output = Device.CreateBuffer( new BufferInfo { Size = 32, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
				Device.WriteBuffer<float>( output, [9, 9, 9, 9, 9, 9, 9, 9] );
				var readback = Device.CreateBuffer( new BufferInfo { Size = 32, Memory = MemoryLocation.Readback, Name = "Output readback" } );
				var list = Device.BeginCommandList( QueueType.Graphics, "Short constant buffer" );
				var context = new GraphicsContext( Device, drawer, list );
				var attributes = new ShaderAttributes();
				attributes.Set( "Output", output );
				attributes.SetData( "Settings", System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>( [1, 2, 3, 4] ).ToArray() );
				Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );
				context.CopyToReadback( output, 0, readback, 32 );
				Device.Wait( Device.Submit( list ) );

				var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( Device.Map( readback ).ToArray() ).ToArray();
				CollectionAssert.AreEqual( new float[] { 1, 2, 3, 4, 0, 0, 0, 0 }, floats, $"what was given, then zeros (material objects {objects})" );
				context.Release();
				Device.Destroy( output );
				Device.Destroy( readback );
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
