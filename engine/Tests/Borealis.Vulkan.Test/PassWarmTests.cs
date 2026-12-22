using Borealis.Backend;
using Borealis.Content;
using Borealis.ShaderRuntime;
using Borealis.Slang;
using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

[TestClass]
public class PassWarmTests
{
	[TestMethod]
	public async Task WarmSkipsFailuresWithoutCompilingAndRetainsSurfaceRecords()
	{
		var folder = Directory.CreateTempSubdirectory( "borealis-warm-" ).FullName;
		try
		{
			var core = Path.Combine( folder, "core" );
			var shaders = Directory.CreateDirectory( Path.Combine( core, "shaders" ) ).FullName;
			File.WriteAllBytes( Path.Combine( shaders, "broken.shader_c" ), "SLGC"u8.ToArray() );
			var obsolete = PrecompiledShaderArchive.Write( new RuntimeShader { Name = "obsolete" } );
			BinaryPrimitives.WriteInt32LittleEndian( obsolete.AsSpan( 4 ), PrecompiledShaderArchive.Version + 1 );
			File.WriteAllBytes( Path.Combine( shaders, "obsolete.shader_c" ), obsolete );
			var pass = Path.Combine( shaders, "pass.shader_c" );
			File.WriteAllBytes( pass, PrecompiledShaderArchive.Write( new RuntimeShader { Name = "pass" } ) );
			var surface = Path.Combine( shaders, "surface.shader_c" );
			File.WriteAllBytes( surface, PrecompiledShaderArchive.Write( new RuntimeShader
			{
				Name = "surface",
				Surface = new CompiledShader { Name = "surface", Passes = new Dictionary<string, CompiledPass>() }
			} ) );
			var messages = new List<string>();
			var modules = new PassModules( null, new ContentFiles( core ), null ) { Info = messages.Add };
			await modules.Warm();
			Assert.AreEqual( 2, messages.Count( x => x.Contains( "Skipping shader warmup", StringComparison.Ordinal ) ) );
			Assert.IsFalse( Directory.Exists( Path.Combine( folder, ".source2" ) ), "Warm must not start source recovery." );
			Assert.IsTrue( PrecompiledSurfaceShaders.Contains( surface ), "The surface read by warming must be reused by its loader." );
			using var surfaceLock = File.Open( surface, FileMode.Open, FileAccess.ReadWrite, FileShare.None );
			Assert.IsNotNull( modules.Describe( pass ), "The valid pass was warmed despite the damaged files." );
			Assert.IsNotNull( PrecompiledSurfaceShaders.Load( surface ), "Loading a warmed surface must not reopen its file." );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
