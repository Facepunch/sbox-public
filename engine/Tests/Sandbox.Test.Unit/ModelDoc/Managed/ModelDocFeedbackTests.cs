using Editor.ModelDoc;
using System.IO;
using Sandbox;
using Sandbox.ModelDoc.Document;
using System.Linq;

namespace ModelDocManagedTests;

[TestClass]
public class ModelDocFeedbackTests
{
	[TestMethod]
	public void FailedPasteRefreshesTheRestoredDocumentWithoutAddingUndo()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.AddNode( "RenderMeshFile" );
		presenter.CopyNode( document.RootNode );
		var notifications = 0;
		presenter.Changed += () => notifications++;
		presenter.PasteAsChild();
		Assert.AreEqual( 1, notifications );
		Assert.AreEqual( "RenderMeshFile", presenter.SelectedNode.ClassName );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( 0, document.RootNode.Children.Count );
	}

	[TestMethod]
	public void NewMeshHasNativeDefaultsAndEditableSource()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.StatusChanged += message => System.Console.WriteLine( message );
		presenter.AddNode( "RenderMeshFile" );
		var mesh = presenter.SelectedNode;
		Assert.AreEqual( "RenderMeshFile", mesh.ClassName );
		Assert.AreEqual( "RenderMeshList", mesh.Parent.ClassName );
		var properties = ModelDocPropertyAdapter.GetProperties( document, mesh, null ).ToDictionary( x => x.Name );
		Assert.AreEqual( "", ((Kv3StringValue)properties["filename"].Value).Value );
		Assert.AreEqual( 1.0, ((Kv3DoubleValue)properties["import_scale"].Value).Value, 0.0001 );
		Assert.AreEqual( "", ((Kv3StringValue)properties["parent_bone"].Value).Value );
		Assert.IsTrue( properties["filename"].IsEditable );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( 0, document.RootNode.Children.Count );
	}

	[TestMethod]
	public void PastingOnALeafFindsItsListAndUndoRemovesOnlyTheCopy()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.StatusChanged += message => System.Console.WriteLine( message );
		presenter.AddNode( "RenderMeshFile" );
		presenter.SetNodeProperty( presenter.SelectedNode, "filename", new Kv3StringValue( "models/walk.fbx" ) );
		presenter.FinishContinuousEdit();
		presenter.CopyNode( presenter.SelectedNode );
		presenter.PasteAsChild();
		Assert.AreEqual( 2, document.RootNode.Children.Single().Children.Count );
		Assert.AreEqual( "RenderMeshList", presenter.SelectedNode.Parent.ClassName );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( 1, document.RootNode.Children.Single().Children.Count );
	}

	[TestMethod]
	public void MultipleSelectionDeletesParentsOnlyOnceAndRestoresOnUndo()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.StatusChanged += message => System.Console.WriteLine( message );
		presenter.AddNode( "RenderMeshFile" );
		var animation = presenter.SelectedNode;
		presenter.SelectMany( [animation.Path, animation.Parent.Path] );
		Assert.AreEqual( 2, presenter.SelectedNodes.Count() );
		presenter.DeleteSelected();
		Assert.AreEqual( 0, document.RootNode.Children.Count );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( "RenderMeshFile", document.RootNode.Children.Single().Children.Single().ClassName );
	}

	[TestMethod]
	public void MissingDefaultPropertiesAreVisibleWithoutChangingSource()
	{
		var document = ModelDocDocument.CreateEmpty();
		var presenter = new ModelDocPresenter( document );
		presenter.StatusChanged += message => System.Console.WriteLine( message );
		presenter.AddNode( "RenderMeshFile" );
		var mesh = presenter.SelectedNode;
		mesh.RemoveMember( "import_scale" );
		document.AcceptSavedBaseline();
		var properties = ModelDocPropertyAdapter.GetProperties( document, mesh, null );
		Assert.IsTrue( properties.Any( x => x.Name == "import_scale" ) );
		Assert.IsFalse( document.IsDirty );
		Assert.IsFalse( mesh.TryGetMember( "import_scale", out _ ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SaveChecksStaleModelAndPrefabsBeforeWriting( bool stalePrefab )
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-modeldoc-save-" );
		var paths = new[] { "main.vmdl", "first.vmdl_prefab", "second.vmdl_prefab" }.Select( name => Path.Combine( folder.FullName, name ) ).ToArray();
		try
		{
			foreach ( var path in paths )
				ModelDocDocument.CreateEmpty().Save( path );

			var documents = paths.Select( path => ModelDocDocument.Load( path ) ).ToArray();
			var presenter = new ModelDocPresenter( documents[0] )
			{
				ResolveExternalDocument = node => documents.Skip( 1 ).Single( doc => doc.RootNode.Equals( node ) )
			};
			foreach ( var document in documents.Skip( 1 ) )
				presenter.GetNodePresenter( document.RootNode );

			foreach ( var document in documents )
				document.RootNode.SetMember( "note", new Kv3StringValue( "Pending edit" ) );

			var external = ModelDocDocument.Load( paths[stalePrefab ? 2 : 0] );
			external.RootNode.SetMember( "note", new Kv3StringValue( "External edit" ) );
			external.Save();
			var before = paths.Select( File.ReadAllText ).ToArray();

			Assert.IsFalse( presenter.Save() );
			CollectionAssert.AreEqual( before, paths.Select( File.ReadAllText ).ToArray() );
			Assert.IsTrue( documents.All( x => x.HasUnsavedEdits ) );
		}
		finally
		{
			foreach ( var path in paths )
				File.Delete( path );
			folder.Delete();
		}
	}

	[TestMethod]
	public void SavesPrefabEditsWhenTheUneditedMainSourceChangedOnDisk()
	{
		var folder = Directory.CreateTempSubdirectory( "sbox-modeldoc-save-" );
		var mainPath = Path.Combine( folder.FullName, "main.vmdl" );
		var prefabPath = Path.Combine( folder.FullName, "linked.vmdl_prefab" );
		try
		{
			ModelDocDocument.CreateEmpty().Save( mainPath );
			ModelDocDocument.CreateEmpty().Save( prefabPath );
			var main = ModelDocDocument.Load( mainPath );
			var prefab = ModelDocDocument.Load( prefabPath );
			var presenter = new ModelDocPresenter( main ) { ResolveExternalDocument = _ => prefab };
			presenter.GetNodePresenter( prefab.RootNode );
			prefab.RootNode.SetMember( "note", new Kv3StringValue( "Pending edit" ) );

			var external = ModelDocDocument.Load( mainPath );
			external.RootNode.SetMember( "note", new Kv3StringValue( "External edit" ) );
			external.Save();
			var expected = File.ReadAllText( mainPath );

			Assert.IsTrue( presenter.Save() );
			Assert.IsFalse( presenter.IsDirty );
			Assert.AreEqual( expected, File.ReadAllText( mainPath ) );
			Assert.AreEqual( "Pending edit", ((Kv3StringValue)ModelDocDocument.Load( prefabPath ).RootNode.GetMember( "note" )).Value );
		}
		finally
		{
			File.Delete( mainPath );
			File.Delete( prefabPath );
			folder.Delete();
		}
	}

	[TestMethod]
	public void PrefabEditsUseTheirOwnHistoryAndParticipateInDiscard()
	{
		var document = ModelDocDocument.CreateEmpty();
		var prefab = ModelDocDocument.CreateEmpty();
		var prefabEditor = new ModelDocPresenter( prefab );
		prefabEditor.AddNode( "RenderMeshFile" );
		prefab.AcceptSavedBaseline();
		var node = prefabEditor.SelectedNode;
		var presenter = new ModelDocPresenter( document ) { ResolveExternalDocument = _ => prefab };
		var owner = presenter.GetNodePresenter( node );
		presenter.SetNodeProperty( node, "filename", new Kv3StringValue( "changed.fbx" ) );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( presenter.IsDirty );
		Assert.IsFalse( document.IsDirty );
		Assert.IsFalse( document.CanUndo );
		Assert.IsTrue( owner.Undo() );
		Assert.IsFalse( presenter.IsDirty );
		Assert.IsTrue( owner.Redo() );
		presenter.DiscardChanges();
		Assert.IsFalse( presenter.IsDirty );
	}
}
