using System.Collections.Generic;
using Sandbox;
using Sandbox.ModelDoc.Document;

namespace ModelDocDocumentTests;

/// <summary>
/// Pins down when a held ModelDocNode stays usable. A committed edit keeps identities, but restoring a
/// snapshot (rollback, undo, redo) rebuilds the KV3 and detaches every handle, so UI holding nodes has
/// to re-resolve them by path afterwards.
/// </summary>
[TestClass]
public class ModelDocEditIdentityTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private static ModelDocDocument Load() => ModelDocDocument.Parse( $$"""
		{{Header}}
		{
			rootNode =
				{
					_class = "RootNode"
					children =
					[
						{
							_class = "RenderMeshList"
							children =
							[
								{ _class = "RenderMeshFile" name = "idle" filename = "idle.fbx" },
								{ _class = "RenderMeshFile" name = "walk" filename = "walk.fbx" },
							]
						},
					]
				}
		}
		""" );

	[TestMethod]
	public void CommittedEditKeepsNodePathsResolvable()
	{
		var document = Load();
		var list = document.RootNode.Children[0];
		var walk = list.Children[1];
		var walkPath = walk.Path;

		using ( var edit = document.BeginEdit( "Edit note" ) )
		{
			list.SetMember( "note", new Kv3StringValue( "hello" ) );
			edit.Commit();
		}

		Assert.AreEqual( walkPath, walk.Path, "a held node lost its path after a committed edit" );
		Assert.AreSame( walk.Value, document.RootNode.Children[0].Children[1].Value, "the document rebuilt its node values" );
	}

	[TestMethod]
	public void RolledBackEditDetachesHeldNodes()
	{
		var document = Load();
		var walk = document.RootNode.Children[0].Children[1];
		var walkPath = walk.Path;

		using ( document.BeginEdit( "Edit note" ) )
		{
			document.RootNode.SetMember( "note", new Kv3StringValue( "hello" ) );
		}

		Assert.AreEqual( "$.<detached>", walk.Path, "a rollback is expected to detach held nodes" );
		Assert.IsNotNull( FindByPath( document, walkPath ), "the path itself must still resolve after a rollback" );
	}

	[TestMethod]
	public void UndoDetachesHeldNodesButKeepsPaths()
	{
		var document = Load();
		var walk = document.RootNode.Children[0].Children[1];
		var walkPath = walk.Path;

		document.ExecuteEdit( "Edit note", doc => doc.RootNode.SetMember( "note", new Kv3StringValue( "hello" ) ) );
		document.Undo();

		Assert.AreEqual( "$.<detached>", walk.Path, "undo is expected to detach held nodes" );
		Assert.IsNotNull( FindByPath( document, walkPath ), "the path itself must still resolve after undo" );
	}

	private static ModelDocNode FindByPath( ModelDocDocument document, string path )
	{
		foreach ( var node in Enumerate( document.RootNode ) )
		{
			if ( node.Path == path )
				return node;
		}

		return null;
	}

	private static IEnumerable<ModelDocNode> Enumerate( ModelDocNode node )
	{
		yield return node;

		foreach ( var child in node.Children )
		{
			foreach ( var descendant in Enumerate( child ) )
				yield return descendant;
		}
	}
}
