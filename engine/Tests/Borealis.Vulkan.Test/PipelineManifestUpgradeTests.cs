using Borealis.Backend;
using Borealis.Slang;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

[TestClass]
public class PipelineManifestUpgradeTests
{
	/// <summary>
	/// A pipeline cache is saved with its checksum, and what's read back goes to the driver only if it still has that one. A bit
	/// flipped in each of two words changes it: the top bit of both, however far apart they are, or any bit of one word with any
	/// bit of the next. Version 2's came out the same for two top bits, so that damage went unseen.
	/// </summary>
	[TestMethod]
	public void PipelineCacheChecksumSeesABitFlippedInEachOfTwoWords()
	{
		var payload = new byte[1000];
		new Random( 3 ).NextBytes( payload );
		var saved = PipelineCacheFile.Checksum( payload );
		Assert.AreEqual( saved, PipelineCacheFile.Checksum( payload.ToArray() ), "an intact copy still matches" );

		void AssertSeen( int first, int firstBit, int second, int secondBit )
		{
			var damaged = payload.ToArray();
			damaged[first * 8 + firstBit / 8] ^= (byte)(1 << (firstBit % 8));
			damaged[second * 8 + secondBit / 8] ^= (byte)(1 << (secondBit % 8));
			Assert.AreNotEqual( saved, PipelineCacheFile.Checksum( damaged ), $"bit {firstBit} flipped in word {first} and bit {secondBit} in word {second}" );
		}

		var words = payload.Length / 8;
		for ( int first = 0; first < words; first++ )
		{
			for ( int second = first + 1; second < words; second++ ) AssertSeen( first, 63, second, 63 );
		}

		for ( int bit = 0; bit < 64; bit++ )
		{
			for ( int next = 0; next < 64; next++ ) AssertSeen( 0, bit, 1, next );
		}
	}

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
