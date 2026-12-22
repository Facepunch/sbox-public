using System.Linq;
using Sandbox;
using Sandbox.ModelDoc.Document;

namespace ModelDocDocumentTests;

[TestClass]
public class ModelDocLegacyAnimationTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private const string Legacy = """
		{
			_class = "AnimationList"
			default_root_bone_name = "pelvis"
			children =
			[
				{
					_class = "AnimFile"
					name = "walk"
					source_filename = "walk.fbx"
					start_frame = 0
					end_frame = 30
					children =
					[
						{ _class = "ExtractMotion" extract_tx = true motion_samples = [ 5, 10 ] },
						{ _class = "AnimEvent" event_class = "AE_FOOTSTEP" event_frame = 7 event_keys = { foot = "left" } },
					]
				},
			]
		},
		{
			_class = "PoseParamList"
			children = [ { _class = "PoseParam" name = "move_x" min = -1.0 max = 1.0 } ]
		},
		""";

	[TestMethod]
	public void LegacyAnimationIsPreservedWithoutWarnings()
	{
		var document = Parse();

		Assert.IsFalse( document.Diagnostics.Any( x => x.Severity > ModelDocDiagnosticSeverity.Info ),
			string.Join( "\n", document.Diagnostics.Select( x => $"{x.Code}: {x.Message}" ) ) );
		Assert.AreEqual( 2, document.Diagnostics.Count( x => x.Code == "LegacyAnimation" ) );
	}

	[TestMethod]
	public void EditingTheRestOfTheModelLeavesLegacyAnimationUntouched()
	{
		var document = Parse();
		var before = document.RootNode.Children.Where( x => x.ClassName is "AnimationList" or "PoseParamList" )
			.Select( x => Kv3TextSerializer.WriteValue( x.Value ) ).ToArray();

		document.ExecuteEdit( "Add mesh", doc =>
		{
			var list = doc.CreateNode( "RenderMeshList", doc.RootNode );
			doc.CreateNode( "RenderMeshFile", list ).SetMember( "filename", new Kv3StringValue( "body.fbx" ) );
		} );

		var reparsed = ModelDocDocument.Parse( document.Serialize() );
		var after = reparsed.RootNode.Children.Where( x => x.ClassName is "AnimationList" or "PoseParamList" )
			.Select( x => Kv3TextSerializer.WriteValue( x.Value ) ).ToArray();

		CollectionAssert.AreEqual( before, after );
	}

	[TestMethod]
	public void LegacyAnimationIsReadOnly()
	{
		var document = Parse();
		var animFile = document.RootNode.Children.Single( x => x.ClassName == "AnimationList" ).Children.Single();

		Assert.IsTrue( animFile.IsLegacyAnimation );
		Assert.ThrowsException<ModelDocEditException>( () => animFile.SetMember( "end_frame", new Kv3IntValue( 10 ) ) );
		Assert.ThrowsException<ModelDocEditException>( () => animFile.Parent.RemoveChild( animFile ) );

		// The whole list can still go once it has been converted to clips
		document.RootNode.Children.Single( x => x.ClassName == "PoseParamList" ).Remove();
		Assert.AreEqual( 1, document.RootNode.Children.Count );
	}

	private static ModelDocDocument Parse() => ModelDocDocument.Parse( $$"""
		{{Header}}
		{ rootNode = { _class = "RootNode" children = [ {{Legacy}} ] } }
		""" );
}
