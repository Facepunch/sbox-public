using System;
using System.IO;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// A game's Slang compile (<c>Shader.CompileAsync</c>) writes its source and the files beside it only where they changed
/// (<see cref="Sandbox.Engine.Shaders.GameShaders.WriteSlangSources"/>), and says so: a second compile of the same text writes
/// nothing, so it doesn't tell Borealis.Vulkan's devices a shader file was written (they'd look again for every shader they
/// didn't find).
/// </summary>
[TestClass]
public class SlangSourcesWriteTests
{
	[TestMethod]
	public void OnlyChangedSourcesAreWritten()
	{
		var dir = Directory.CreateTempSubdirectory( "slang-sources-" );
		try
		{
			var path = Path.Combine( dir.FullName, "effects", "water.shader" );
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			(string, byte[])[] siblings = [("common.slang", "module common;\n"u8.ToArray())];
			bool Write( string source, (string, byte[])[] beside ) => Sandbox.Engine.Shaders.GameShaders.WriteSlangSources( path, source, beside, CancellationToken.None ).GetAwaiter().GetResult();

			Assert.IsTrue( Write( "// water\n", siblings ), "first: written" );
			Assert.IsFalse( Write( "// water\n", siblings ), "the same again: nothing written" );
			Assert.IsTrue( Write( "// water, changed\n", siblings ), "the source changed" );
			Assert.IsTrue( Write( "// water, changed\n", [("common.slang", "module common; // changed\n"u8.ToArray())] ), "a file beside it changed" );
			Assert.IsFalse( Write( "// water, changed\n", [("common.slang", "module common; // changed\n"u8.ToArray())] ) );
		}
		finally
		{
			dir.Delete( true );
		}
	}
}
