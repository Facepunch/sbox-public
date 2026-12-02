using Sandbox.Engine.Shaders;
using Sandbox.ShaderCompiler;
using Sandbox.Tasks;
using System.IO;
using System.Linq;

namespace EngineTests;

/// <summary>
/// The compile every editor route goes through (the editor's, hotload, project load) compiles every <c>.shader</c> with
/// Slang into an SLGC <c>.shader_c</c> beside it: a Slang one as it is, a VFX one as the standalone module it converts to,
/// and a VFX one the converter refuses fails with the reason. A <c>.slang</c> module compiles only through what imports it.
/// </summary>
[TestClass]
public class ShaderCompileRouteTest
{
	const string Slang = "#include \"sbox/pass.slangh\"\nMode( Default );\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 1; }\n";

	const string Vfx = "HEADER\n{\n\tDescription = \"route test\";\n}\nMODES\n{\n\tDefault();\n}\nCOMMON\n{\n\t#include \"system.fxc\"\n}\nPS\n{\n\tfloat4 MainPs() : SV_Target0 { return float4( 1, 0, 0, 1 ); }\n}\n";

	static ShaderCompile.Results Compile( string name, string text, out string path )
	{
		var folder = EngineFileSystem.Root.GetFullPath( "/.source2/shadercache/compiled/tests" );
		Directory.CreateDirectory( folder );
		path = Path.Combine( folder, name );
		File.WriteAllText( path, text );
		var file = path;
		return AsyncPump.RunSynchronously( () => ShaderCompile.Compile( file, $"tests/{name}", new ShaderCompileOptions { ForceRecompile = true, ConsoleOutput = false }, default ) );
	}

	static string Output( ShaderCompile.Results result ) => string.Join( "\n", result.Programs.SelectMany( p => p.Output ?? [] ) );

	static void Delete( string path )
	{
		File.Delete( path );
		File.Delete( path + "_c" );
	}

	[TestMethod]
	public void SlangShaderCompilesToItsSlangCompile()
	{
		var result = Compile( "route_slang.shader", Slang, out var path );
		try
		{
			Assert.IsTrue( result.Success, Output( result ) );
			Assert.IsNotNull( result.CompiledShader );
			Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( path + "_c" ), "an SLGC .shader_c" );
		}
		finally
		{
			Delete( path );
		}
	}

	[TestMethod]
	public void VfxShaderCompilesAsTheModuleItConvertsTo()
	{
		var result = Compile( "route_vfx.shader", Vfx, out var path );
		try
		{
			Assert.IsTrue( result.Success, Output( result ) );
			Assert.IsTrue( ShaderFormat.IsSlangCompiledFile( path + "_c" ), "an SLGC .shader_c, not a vfx resource" );
			var module = SlangOutput.At( path + "_c" ).Sources[0].Text;
			Assert.IsFalse( ShaderFormat.IsVfxSource( module ), "it embeds the converted module" );
			Assert.IsTrue( module.Contains( "sbox/pass.slangh" ), module );
		}
		finally
		{
			Delete( path );
		}
	}

	[TestMethod]
	public void RefusedVfxShaderFailsWithTheReason()
	{
		var result = Compile( "route_vertex_only.shader", Vfx.Replace( "PS\n{", "VS\n{" ), out var path );
		try
		{
			Assert.IsFalse( result.Success );
			StringAssert.Contains( Output( result ), "no pixel or compute stage" );
			Assert.IsFalse( File.Exists( path + "_c" ) );
		}
		finally
		{
			Delete( path );
		}
	}

	[TestMethod]
	public void SlangModuleIsntCompiledAlone()
	{
		var result = Compile( "route_module.slang", "module route_module;\n", out var path );
		try
		{
			Assert.IsTrue( result.Slang && result.Success && result.Skipped );
			Assert.IsFalse( File.Exists( path + "_c" ) );
		}
		finally
		{
			Delete( path );
		}
	}
}
