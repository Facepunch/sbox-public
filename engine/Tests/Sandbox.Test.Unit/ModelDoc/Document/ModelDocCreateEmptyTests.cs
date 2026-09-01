using Sandbox;
using Sandbox.ModelDoc.Document;

namespace ModelDocDocumentTests;

[TestClass]
public class ModelDocCreateEmptyTests
{
	[TestMethod]
	public void CreatesCurrentFormatDocumentWithRootNode()
	{
		var document = ModelDocDocument.CreateEmpty();

		Assert.AreEqual( "RootNode", document.RootNode.ClassName );
		Assert.AreEqual( ModelDocFormats.CurrentVersion, ModelDocFormats.ResolveFromHeader( document.Kv3.Header ).Version );
		Assert.AreEqual( 0, document.RootNode.Children.Count );
		Assert.AreEqual( 0, document.Validate().Count );
	}

	[TestMethod]
	public void SerializesBackToAParsableDocument()
	{
		var document = ModelDocDocument.CreateEmpty();
		document.ExecuteEdit( "Add List", doc => doc.CreateNode( "DynamicConfigList", doc.RootNode ) );

		var round = ModelDocDocument.Parse( document.Serialize() );

		Assert.AreEqual( 1, round.RootNode.Children.Count );
		Assert.AreEqual( "DynamicConfigList", round.RootNode.Children[0].ClassName );
	}
}
