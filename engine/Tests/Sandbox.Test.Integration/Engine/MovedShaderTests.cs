namespace EngineTests;

/// <summary>
/// An engine shader that moved into a folder by role (<c>Borealis.Source2.Shaders.ShaderAliases.Moved</c>) is found by its
/// old path through the engine's API: the same <see cref="Shader"/> and the same material as by its new one.
/// </summary>
[TestClass]
public class MovedShaderTests
{
	[TestMethod]
	public void OldPathsFindTheShaderWhereItIsNow()
	{
		var now = Shader.Load( "shaders/passes/frame/copytexture.shader" );
		Assert.IsNotNull( now );
		Assert.AreSame( now, Shader.Load( "shaders/copytexture.shader" ) );
		Assert.AreSame( now, Shader.Load( "copytexture" ) );
		Assert.AreEqual( "shaders/passes/frame/copytexture.shader", Shader.Load( "shaders/copytexture.shader_c" ).ResourcePath );

		var gizmo = Shader.Load( "shaders/gizmo/gizmo_line.shader" );
		Assert.AreEqual( "shaders/tools/gizmo/gizmo_line.shader", gizmo.ResourcePath );
	}

	[TestMethod]
	public void OldPathsMakeTheSameMaterial()
	{
		var now = Material.FromShader( "shaders/passes/frame/downsample_cs.shader" );
		Assert.IsNotNull( now );
		Assert.AreSame( now, Material.FromShader( "shaders/downsample_cs.shader" ) );
		Assert.AreSame( now, Material.FromShader( "downsample_cs" ) );
	}
}
