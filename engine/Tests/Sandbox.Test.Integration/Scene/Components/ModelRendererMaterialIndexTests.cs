namespace SceneTests.Components;

// Material indices come from game code and scene JSON, native stores overrides in an array indexed by them
[TestClass]
public class ModelRendererMaterialIndexTests
{
	[TestMethod]
	[DataRow( -1 )]
	[DataRow( int.MinValue )]
	[DataRow( 1 << 24 )]
	public void OverrideOutsideTheModelsMaterialsIsIgnored( int index )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var renderer = scene.CreateObject().Components.Create<ModelRenderer>();
		renderer.Model = Model.Builder.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() ).Create();
		var material = Material.Load( ResourceTests.CompiledModelBoundsTests.MaterialPath );
		scene.GameTick();
		Assert.IsTrue( renderer.SceneObject.IsValid() );

		renderer.Materials.SetOverride( index, material );
		renderer.Materials.SetOverride( 0, material );

		Assert.AreSame( material, renderer.Materials.GetOverride( 0 ) );
	}
}
