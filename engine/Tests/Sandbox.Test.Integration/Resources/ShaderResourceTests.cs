namespace ResourceTests;

/// <summary>
/// A shader is a managed resource: one per path, whatever form the path is given in, and nothing native behind it.
/// </summary>
[TestClass]
public class ShaderResourceTests
{
	/// <summary>Every form of a shader's path finds the same shader, known by its source's path.</summary>
	[TestMethod]
	public void OneShaderPerPath()
	{
		var shader = Shader.Load( "shaders/glass.shader" );
		Assert.IsNotNull( shader );
		Assert.IsTrue( shader.IsValid );
		Assert.AreEqual( "shaders/glass.shader", shader.ResourcePath );

		Assert.AreSame( shader, Shader.Load( "shaders/glass.shader_c" ) );
		Assert.AreSame( shader, Shader.Load( "/shaders/glass.shader" ) );
		Assert.AreSame( shader, Shader.Load( "shaders/glass" ) );
		Assert.AreNotSame( shader, Shader.Load( "shaders/complex.shader" ) );
	}

	/// <summary>
	/// A Slang shader's compile describes no material inputs (its module does, MaterialInputs), so its schema is empty, as
	/// it was when vfx read the file.
	/// </summary>
	[TestMethod]
	public void SlangShaderHasAnEmptySchema()
	{
		var schema = Shader.Load( "shaders/glass.shader" ).Schema;
		Assert.IsNotNull( schema );
		Assert.AreEqual( 0, schema.Variables.Count );
		Assert.AreEqual( 0, schema.Combos.Count );
	}

	/// <summary>A material made from a shader names it, and its shader is the one it was made from.</summary>
	[TestMethod]
	public void MaterialFromShaderNamesIt()
	{
		var shader = Shader.Load( "shaders/glass.shader" );
		var material = Material.Create( "test_shader_resource_material", shader );
		Assert.IsNotNull( material );
		Assert.AreEqual( "shaders/glass.shader", material.ShaderName );
		Assert.AreSame( shader, material.Shader );
	}
}
