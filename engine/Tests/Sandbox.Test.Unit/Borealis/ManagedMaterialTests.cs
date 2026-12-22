namespace BorealisTests;

[TestClass]
public class ManagedMaterialTests
{
	[TestMethod]
	public void UiMaterialsAndCopiesNeedNoNativeEngine()
	{
		var material = Material.CreateManaged( "shaders/ui/ui_basic.shader" );
		Material copy = null;
		try
		{
			Assert.IsTrue( material.IsValid );
			Assert.IsFalse( material.native.IsValid );
			Assert.IsTrue( material.Attributes.IsManaged );
			material.Attributes.Set( "Opacity", 0.5f );
			material.Set( "Scale", 2f );
			material.SetFeature( "F_TEST", 1 );
			copy = material.CreateCopy();
			Assert.AreEqual( material.ShaderName, copy.ShaderName );
			Assert.AreEqual( 2f, copy.GetVector4( "Scale" ).x );
			Assert.AreEqual( 1, copy.GetFeature( "F_TEST" ) );
			Assert.AreEqual( 0.5f, copy.Attributes.GetFloat( "Opacity" ) );
			copy.Set( "Scale", 3f );
			Assert.AreEqual( 2f, material.GetVector4( "Scale" ).x );
			Assert.IsFalse( copy.native.IsValid );
		}
		finally
		{
			copy?.Destroy();
			material.Destroy();
		}
		Assert.IsFalse( material.IsValid );
	}
}
