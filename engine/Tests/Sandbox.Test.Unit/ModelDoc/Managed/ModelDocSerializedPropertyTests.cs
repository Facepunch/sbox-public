using Editor.ModelDoc;
using Sandbox.ModelDoc.Document;
using System;

namespace ModelDocManagedTests;

[TestClass]
public class ModelDocSerializedPropertyTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private static ModelDocDocument CreateDocument() => ModelDocDocument.Parse( Header + """
		{ rootNode = { _class = "RootNode" settings = { enabled = false } entries = [ { enabled = false } ] } }
		""" );

	[DataTestMethod]
	[DataRow( "settings" )]
	[DataRow( "entries" )]
	public void NestedEditsCanBeUndoneAndRedone( string name )
	{
		var document = CreateDocument();
		var before = document.Serialize();
		var presenter = new ModelDocPresenter( document );
		var property = new ModelDocSerializedObject( presenter, document.RootNode ).GetProperty( name );
		Assert.IsTrue( property.TryGetAsObject( out var nested ) );
		if ( name == "entries" )
		{
			Assert.IsTrue( nested.GetProperty( "0" ).TryGetAsObject( out var entry ) );
			nested = entry;
		}

		nested.GetProperty( "enabled" ).SetValue( true );
		presenter.FinishContinuousEdit();
		var after = document.Serialize();
		Assert.AreNotEqual( before, after );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
		Assert.IsTrue( presenter.Redo() );
		Assert.AreEqual( after, document.Serialize() );
	}

	[TestMethod]
	public void RepeatedEditsDoNotShareMutableValuesWithTheDocument()
	{
		var document = CreateDocument();
		var presenter = new ModelDocPresenter( document );
		var property = new ModelDocSerializedObject( presenter, document.RootNode ).GetProperty( "settings" );
		Assert.IsTrue( property.TryGetAsObject( out var nested ) );
		var enabled = nested.GetProperty( "enabled" );
		enabled.SetValue( true );
		presenter.FinishContinuousEdit();
		var first = document.Serialize();

		enabled.SetValue( false );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( first, document.Serialize() );
	}

	[TestMethod]
	public void ScalarReadsReflectTheLatestUnfinishedEdit()
	{
		var document = CreateDocument();
		document.RootNode.SetMember( "custom_text", new Kv3StringValue( "before" ) );
		var presenter = new ModelDocPresenter( document );
		var property = new ModelDocSerializedObject( presenter, document.RootNode ).GetProperty( "custom_text" );
		property.SetValue( "after" );
		Assert.AreEqual( "after", property.GetValue<string>() );
		presenter.FinishContinuousEdit();
	}

	[TestMethod]
	public void NumberTypedAsTextIsStoredAsANumber()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.AddNode( "ModelModifier_ScaleAndMirror" );
		var node = presenter.SelectedNode;
		var property = new ModelDocSerializedObject( presenter, node ).GetProperty( "scale" );

		// NumberEntry writes its text
		property.SetValue( "2.5" );
		property.SetValue( "-" );
		presenter.FinishContinuousEdit();

		Assert.IsTrue( node.TryGetMember( "scale", out var scale ) );
		Assert.AreEqual( 2.5, ((Kv3DoubleValue)scale).Value );
		Assert.AreEqual( 0, document.Diagnostics.Count( x => x.Severity == ModelDocDiagnosticSeverity.Error ) );
	}

	[TestMethod]
	public void SuggestionsAndViewportPickingBelongToTheOwningPresenter()
	{
		var document = ModelDocDocument.Parse( Header + """
			{ rootNode = { _class = "RootNode" children = [ { _class = "AttachmentList" children = [ { _class = "Attachment" parent_bone = "" } ] } ] } }
			""" );
		var first = new ModelDocPresenter( document ) { ExternalSuggestions = _ => ["first_bone"] };
		var second = new ModelDocPresenter( document ) { ExternalSuggestions = _ => ["second_bone"] };
		var node = document.RootNode.Children.Single().Children.Single();
		var firstProperty = (ModelDocSerializedProperty)new ModelDocSerializedObject( first, node ).GetProperty( "parent_bone" );
		var secondProperty = (ModelDocSerializedProperty)new ModelDocSerializedObject( second, node ).GetProperty( "parent_bone" );
		Assert.IsTrue( firstProperty.TryGetAttribute<ModelDocChoicesAttribute>( out var firstChoices ) );
		Assert.IsTrue( secondProperty.TryGetAttribute<ModelDocChoicesAttribute>( out var secondChoices ) );
		CollectionAssert.Contains( firstChoices.Choices, "first_bone" );
		CollectionAssert.DoesNotContain( firstChoices.Choices, "second_bone" );
		CollectionAssert.Contains( secondChoices.Choices, "second_bone" );
		CollectionAssert.DoesNotContain( secondChoices.Choices, "first_bone" );

		first.PickRequested = ( _, picked ) => picked( "first_bone" );
		second.PickRequested = ( _, _ ) => Assert.Fail( "Picked in another window." );
		string result = null;
		firstProperty.PickInViewport( picked => result = picked );
		Assert.AreEqual( "first_bone", result );
	}

	[TestMethod]
	public void DragTargetQueryRejectsAnotherDocumentsNodeAtTheSamePath()
	{
		var firstDocument = ModelDocDocument.CreateEmpty();
		var first = firstDocument.CreateFolder( "First", firstDocument.RootNode );
		var secondDocument = ModelDocDocument.CreateEmpty();
		var second = secondDocument.CreateFolder( "Second", secondDocument.RootNode );
		var presenter = new ModelDocPresenter( secondDocument );
		Assert.AreEqual( first.Path, second.Path );
		Assert.IsFalse( presenter.GetReparentTargets( first ).Any() );
		Assert.IsTrue( presenter.GetReparentTargets( second ).Any( x => x.Equals( secondDocument.RootNode ) ) );
		Assert.AreEqual( secondDocument.RootNode.Path, presenter.SelectedPath );
	}
}
