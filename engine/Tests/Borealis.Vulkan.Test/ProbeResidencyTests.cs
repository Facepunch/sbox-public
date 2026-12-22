using Borealis;
using Borealis.Backend;
using Borealis.Content;
using Sandbox;
using System.IO;
using System.Threading;
using LightProbeVolume = Borealis.LightProbeVolume;

namespace BorealisVulkanTests;

[TestClass]
[DoNotParallelize]
public class ProbeResidencyTests : GpuTest
{
	// One 4x4 BC6H block per face, all six faces of a probe volume in one mip.
	static byte[] ProbeFile()
	{
		var data = new byte[68 + 6 * 16];
		data[0] = 68;
		data[4] = 12;
		data[8] = 8;
		data[12] = 1;
		"DATA"u8.CopyTo( data.AsSpan( 16 ) );
		data[20] = 8;
		data[24] = 40;
		var header = data.AsSpan( 28 );
		header[2] = 0x20;
		header[20] = header[22] = 4;
		header[24] = 6;
		header[26] = 19;
		header[27] = 1;
		return data;
	}

	[TestMethod]
	public void OnlyASelectedProbeOccupiesAnImage()
	{
		const string path = "maps/test/lightmaps/volume.vtex";
		const string other = "maps/test/lightmaps/other.vtex";
		var folder = Directory.CreateTempSubdirectory( "borealis-probe-" );
		try
		{
			var file = Path.Combine( folder.FullName, "probe.vtex_c" );
			File.WriteAllBytes( file, ProbeFile() );
			var content = new ContentFiles( folder.FullName ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? file : null };
			using var backend = new BackendDevice( Device, content );
			backend.BeginFrame();
			foreach ( var name in new[] { path, other } )
			{
				Assert.IsTrue( SpinWait.SpinUntil( () => backend.HoldProbeAsync( name, out _ ), 5000 ) );
				Assert.IsTrue( backend.ProbeDeferred( name ) );
				Assert.AreEqual( (1, false), backend.TextureLife( name ) );
			}

			Assert.IsTrue( backend.HoldProbeAsync( path, out _ ), "a second world shares the read" );
			Assert.AreEqual( (2, false), backend.TextureLife( path ) );
			var probe = new LightProbeVolume { BoxMins = -Vector3.One, BoxMaxs = Vector3.One, Transform = Transform.Zero };
			backend.DeferProbe( probe, path, null, null, 1, 0, default );
			var standIn = new LightProbeVolume();
			standIn.CopyFrom( probe );
			probe.UploadRequested();
			Assert.IsFalse( Device.ListTextures().Any( t => t.Info.Name == path || t.Info.Name == other ) );

			// Setup of an included world can be the first reader. Remove the file to rule out a second read.
			File.Delete( file );
			var attributes = (BackendParameters)standIn.RequestAttributes();
			standIn.UploadRequested();
			probe.UploadRequested();
			Device.WaitIdle();
			var uploaded = Device.ListTextures().Single( t => t.Info.Name == path );
			Assert.AreEqual( 6, uploaded.Info.Depth );
			Assert.IsFalse( backend.ProbeDeferred( path ) );
			Assert.AreSame( probe.Attributes, attributes );
			Assert.IsNotNull( attributes.Get( new StringToken( "PerBatchLightProbeVolumeConstantBuffer_t" ) ) );
			Assert.IsTrue( backend.ProbeDeferred( other ) );
			backend.ReleaseTexture( other );
			Assert.IsFalse( backend.ProbeDeferred( other ) );
			Assert.IsFalse( Device.ListTextures().Any( t => t.Info.Name == other ) );
			var held = backend.HeldTexture( path );
			backend.ReleaseTexture( path );
			Assert.IsTrue( held.IsValid );
			backend.ReleaseTexture( path );
			Assert.IsFalse( held.IsValid );
		}
		finally
		{
			folder.Delete( true );
		}
	}
}
