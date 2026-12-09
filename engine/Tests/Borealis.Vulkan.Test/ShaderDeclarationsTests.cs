using Borealis.Backend;
using Borealis.Source2.Shaders;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// What a shader declares about itself (<see cref="ShaderDeclarations"/>): <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c>,
/// which keeps the sun shadow views' receiver masks off for the views an effect draws in, read from a shader with only a module
/// (no compiled combos to carry it) and from a compiled one.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ShaderDeclarationsTests : GpuTest
{
	static string Module( bool declares ) => "#include \"sbox/pass.slangh\"\nMode( Default );\n"
		+ (declares ? "BoolAttribute( ReadsSunShadowsOffSurfaces, true );\n" : "")
		+ "#if ( PROGRAM == VFX_PROGRAM_CS )\n[shader( \"compute\" )] [numthreads( 8, 8, 1 )] void MainCs( uint3 vThread : SV_DispatchThreadID ) { }\n#endif\n";

	/// <summary>
	/// A compute shader with only its module, read by path as the device loads one: its material (as
	/// <see cref="Borealis.GpuDevice.MaterialFromShader"/> makes it, with no material file) says it reads the sun's shadows off
	/// surfaces when the module declares it, and not when it doesn't.
	/// </summary>
	[TestMethod]
	public void AModuleOnlyShaderDeclaresItReadsSunShadows()
	{
		var folder = Path.Combine( Path.GetTempPath(), "declarations-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shafts_cs.shader" ), Module( true ) );
			File.WriteAllText( Path.Combine( folder, "blur_cs.shader" ), Module( false ) );
			using var backend = new BackendDevice( Device );

			var shafts = backend.Passes.Describe( Path.Combine( folder, "shafts_cs.shader_c" ) );
			Assert.IsNotNull( shafts );
			Assert.IsTrue( shafts.ModuleOnly );
			Assert.IsTrue( ShaderDeclarations.ReadsSunShadows( shafts ) );
			using var material = new BackendMaterial( "shafts", shafts, null, null );
			Assert.IsTrue( material.ReadsSunShadowsOffSurfaces, "its material, made from the shader alone" );

			var blur = backend.Passes.Describe( Path.Combine( folder, "blur_cs.shader_c" ) );
			Assert.IsFalse( ShaderDeclarations.ReadsSunShadows( blur ) );
			using var plain = new BackendMaterial( "blur", blur, null, null );
			Assert.IsFalse( plain.ReadsSunShadowsOffSurfaces );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>A compiled shader's declarations come from its static combos: the sky's <c>BoolAttribute( sky, true )</c>.</summary>
	[TestMethod]
	public void ACompiledShaderDeclaresWhatItsCombosExport()
	{
		using var backend = new BackendDevice( Device );
		var sky = backend.Shaders.Load( "shaders/sky.shader" ) ?? throw Missing.ContentError( "sky.shader isn't compiled" );
		Assert.IsTrue( ShaderDeclarations.Declares( sky, "sky" ) );
		Assert.IsFalse( ShaderDeclarations.ReadsSunShadows( sky ) );
	}
}
