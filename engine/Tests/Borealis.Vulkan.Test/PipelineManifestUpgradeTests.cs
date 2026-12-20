using Borealis.Backend;
using Borealis.Slang;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

[TestClass]
public class PipelineManifestUpgradeTests
{
	[TestMethod]
	public void OldPartsCannotQueueSavedSpirv()
	{
		var file = Path.GetTempFileName();
		try
		{
			// Even a well-formed line can reference a shader with overlapping sampler bindings.
			File.WriteAllLines( file, ["borealis pipeline parts 1\t1", "1\tF\t00000000000000000000000000000001\tMainPs\t-\t"] );
			var manifest = new PipelinePartManifest( file );
			Assert.AreEqual( 0, manifest.ShadersByRank().Count );
			Assert.IsNull( manifest.Take( 1 ) );

			var line = PipelinePartManifest.WriteCompute( new ComputePipelineInfo { Entry = "MainCs" }, 2, [] );
			manifest.Use( line, 2 );
			Assert.IsTrue( manifest.Save() );
			var next = new PipelinePartManifest( file );
			Assert.AreEqual( 1, next.Loaded );
			Assert.AreEqual( line, next.Take( 2 ).Single().Line );
		}
		finally
		{
			File.Delete( file );
		}
	}

	[TestMethod]
	public void OldSurfaceRequestsCannotReplayDuplicateSpecializations()
	{
		var file = Path.GetTempFileName();
		try
		{
			const string old = "rock.shader\tForward\t0\t0\t\t0\t0\t1\t42\tnLight=1,nLight=1\t-\t0\t1\t1\t0\t0\t0\t0\t0\t0\t0\t0\t0";
			File.WriteAllLines( file, ["borealis surface pipelines 1", old] );
			var manifest = new SurfacePipelineManifest( file );
			Assert.AreEqual( 0, manifest.Loaded );

			var vertex = new CompiledStage { Specializations = [new SpecializationSlot( 7, "Light", null )] };
			var pass = new SurfaceProgram.PassObjects { Pass = new CompiledPass { Name = "Forward", Vertex = vertex } };
			manifest.Record( "rock.shader", new SurfacePipelineManifest.Request( pass, new VertexLayout( 0, [] ), default, default, 1,
				[new SpecializationConstant( 7, 1 )], null, 42, default, false, false, false, false ) );
			Assert.IsTrue( manifest.Save() );
			Assert.AreEqual( 1, new SurfacePipelineManifest( file ).Loaded );
			Assert.AreEqual( "nLight=1", File.ReadAllLines( file )[1].Split( '\t' )[9] );
		}
		finally
		{
			File.Delete( file );
		}
	}
}
