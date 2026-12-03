using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A pass module's stage compiled again when only a header it includes is edited (a <c>.slangh</c>, the module's own text
/// unchanged): told the file was written, the same shader handle's next dispatch runs the new code, not the stage compiled
/// before. A shader file written that it doesn't read keeps the stage.
/// </summary>
[TestClass]
public class IncludeEditTests : GpuTest
{
	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "include_edit_value.slangh"
		RWStructuredBuffer<float> Output;
		[shader( "compute" )] [numthreads( 1, 1, 1 )] void MainCs() { Output[0] = EDIT_VALUE; }
		""";

	[TestMethod]
	public void AnEditedIncludeCompilesTheStageAgain()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-include-edit-{Guid.NewGuid():N}" );
		var shaders = Path.Combine( folder, "shaders" );
		Directory.CreateDirectory( shaders );
		var header = Path.Combine( shaders, "include_edit_value.slangh" );
		File.WriteAllText( Path.Combine( shaders, "include_edit_test.shader" ), Module );
		File.WriteAllText( header, "#define EDIT_VALUE 1.0\n" );

		var output = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Include edit output" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = 16, Memory = MemoryLocation.Readback, Name = "Include edit readback" } );
		try
		{
			using var backend = new BackendDevice( Device );
			var errors = new List<string>();
			backend.Passes.Error = errors.Add;
			backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/include_edit_test.shader" );
			Assert.IsNotNull( shader, "the module loads" );
			var attributes = new ShaderAttributes();
			attributes.Set( "Output", output );

			float Run()
			{
				var list = Device.BeginCommandList( QueueType.Graphics, "Include edit" );
				var context = new GraphicsContext( Device, drawer, list );
				context.FillBuffer( output, 0, 0, 16 );
				Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ), string.Join( "\n", errors ) );
				context.CopyToReadback( output, 0, readback, 16 );
				context.Finish();
				Device.Wait( Device.Submit( list ) );
				context.Release();
				return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( Device.Map( readback )[..4] )[0];
			}

			Assert.AreEqual( 1.0f, Run() );

			// Another shader's file written: the stage stays
			var compiled = backend.Passes.StagesCompiled;
			backend.Shaders.FileWritten( Path.Combine( shaders, "unrelated.slangh" ) );
			Assert.AreEqual( 1.0f, Run() );
			Assert.AreEqual( compiled, backend.Passes.StagesCompiled, "nothing it reads changed" );

			// Only the header: the module's text, and so its stage key, is the same
			File.WriteAllText( header, "#define EDIT_VALUE 2.0\n" );
			File.SetLastWriteTimeUtc( header, DateTime.UtcNow.AddMinutes( 1 ) );
			backend.Shaders.FileWritten( header );
			Assert.AreEqual( 2.0f, Run(), "the edited header's value" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			Device.Destroy( readback );
			Device.Destroy( output );
			Directory.Delete( folder, true );
		}
	}
}
