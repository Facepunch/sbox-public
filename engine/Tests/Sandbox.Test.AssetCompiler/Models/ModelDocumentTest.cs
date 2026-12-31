using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Models;
using Sandbox.ModelDoc.Schema;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>Documents as a tree of nodes, with prefabs in place.</summary>
[TestClass]
public class ModelDocumentTest
{
	static string Attachment( string name, string members = "" ) => Node( "Attachment", $"name = \"{name}\"\n{members}" );

	static string Prefab( string file ) => Node( "Prefab", $"target_file = \"{file}\"" );

	static string[] Names( ModelContents model, string list = "AttachmentList" ) => [.. model.Document.Singleton( list ).Below.Select( x => x.Name )];

	[TestMethod]
	public void WhatIsDisabledIsNotThere()
	{
		Compile( [Node( "AttachmentList", "", Attachment( "a" ), Attachment( "b", "disabled = true" ), Node( "Folder", "disabled = true", Attachment( "c" ) ) ), Node( "HitboxSetList", "disabled = true", Node( "HitboxSet" ) )], look: model =>
		{
			CollectionAssert.AreEqual( new[] { "a" }, Names( model ) );
			Assert.AreEqual( 0, model.Document.Singleton( "HitboxSetList" ).Children.Count );
		} );
	}

	[TestMethod]
	public void NamesThatAreTakenGetAnotherNumber()
	{
		Compile( [Node( "AttachmentList", "", Attachment( "a" ), Attachment( "A" ), Attachment( "b09" ), Attachment( "b09" ) )], look: model =>
			CollectionAssert.AreEqual( new[] { "a", "A1", "b09", "b010" }, Names( model ) ) );
	}

	[TestMethod]
	public void AnyKindCanHaveTheNameOfAnother()
	{
		Compile( [Bones, Node( "AttachmentList", "", Attachment( "hand" ) )], look: model =>
		{
			Assert.AreEqual( "Attachment", model.Document.Find( ModelDocNamespace.Attachment, "HAND" ).Kind );
			Assert.AreEqual( "Bone", model.Document.Find( ModelDocNamespace.Bone, "hand" ).Kind );
		} );
	}

	[TestMethod]
	public void NodesWithNamesTheyCannotHaveAreLeftOut()
	{
		var made = Compile( [Node( "AttachmentList", "", Attachment( "a b" ), Attachment( "c" ) )], look: model => CollectionAssert.AreEqual( new[] { "c" }, Names( model ) ) );
		StringAssert.Contains( made.Warnings.Single(), "'a b' is left out" );
	}

	[TestMethod]
	public void PrefabsAddToTheListsTheyHave()
	{
		var prefab = Document( [Node( "AttachmentList", "", Attachment( "a", "from = \"prefab\"" ), Attachment( "b" ) ), Node( "HitboxSetList", "", Node( "HitboxSet", "name = \"set\"" ) )] );
		var made = Compile( [Node( "AttachmentList", "", Attachment( "a" ) ), Node( "PrefabList", "", Prefab( "parts.vmdl_prefab" ) )], files: ("parts.vmdl_prefab", prefab), look: model =>
		{
			// The document's own win
			CollectionAssert.AreEqual( new[] { "a", "b" }, Names( model ) );
			Assert.AreEqual( "", model.Document.Find( ModelDocNamespace.Attachment, "a" ).Data.GetString( "from" ) );
			CollectionAssert.AreEqual( new[] { "set" }, Names( model, "HitboxSetList" ) );
		} );
		StringAssert.Contains( made.Warnings.Single(), "is left out, as there's one with its name already" );
	}

	[TestMethod]
	public void WhatIsDisabledLeavesItsNameToPrefabs()
	{
		const string off = "from = \"nowhere\"\ndisabled = true";
		var prefab = Document( [Node( "AttachmentList", "", Node( "Folder", "", Attachment( "c", off ) ), Attachment( "a", "from = \"prefab\"" ), Attachment( "b", "from = \"prefab\"" ), Attachment( "c", "from = \"prefab\"" ) )] );
		var made = Compile( [Node( "AttachmentList", "", Attachment( "a", off ), Node( "Folder", "disabled = true", Attachment( "b" ) ) ), Node( "PrefabList", "", Prefab( "parts.vmdl_prefab" ) )], files: ("parts.vmdl_prefab", prefab), look: model =>
		{
			foreach ( var name in new[] { "a", "b", "c" } ) Assert.AreEqual( "prefab", model.Document.Find( ModelDocNamespace.Attachment, name )?.Data.GetString( "from" ), name );
		} );
		Assert.AreEqual( 0, made.Warnings.Count, string.Join( "\n", made.Warnings ) );
	}

	[TestMethod]
	public void PrefabsInAListAreWhereTheyAre()
	{
		var inner = Document( [Node( "AttachmentList", "", Attachment( "c" ) )] );
		var outer = Document( [Node( "AttachmentList", "", Attachment( "b" ), Prefab( "inner.vmdl_prefab" ) )] );
		Compile( [Node( "AttachmentList", "", Attachment( "a" ), Prefab( "outer.vmdl_prefab" ), Attachment( "d" ) )], files: [("inner.vmdl_prefab", inner), ("outer.vmdl_prefab", outer)], look: model =>
			CollectionAssert.AreEqual( new[] { "a", "b", "c", "d" }, Names( model ) ) );
	}

	[TestMethod]
	public void APrefabInsideAMeshDoesNotModifyIt()
	{
		static string Remove( string stream ) => Node( "RemoveStream", $"stream_name = \"{stream}\"" );

		const string triangle = "v 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvn 0 0 1\nf 1/1/1 2/1/1 3/1/1\n";
		Compile( [Node( "RenderMeshList", "", Node( "RenderMeshFile", "filename = \"a.obj\"", Remove( "texcoord" ), Prefab( "late.vmdl_prefab" ) ) )],
			files: [("a.obj", triangle), ("late.vmdl_prefab", Document( [Remove( "normal" )] ))], look: model =>
				CollectionAssert.AreEqual( new[] { "normal" }, model.Meshes.Values.Single().Mesh.Streams.Select( x => x.Semantic ).ToArray() ) );
	}

	[TestMethod]
	public void APrefabInsideItselfEnds()
	{
		var prefab = Document( [Node( "AttachmentList", "", Attachment( "a" ), Prefab( "me.vmdl_prefab" ) )] );
		Compile( [Node( "AttachmentList", "", Prefab( "me.vmdl_prefab" ) )], files: ("me.vmdl_prefab", prefab), look: model => CollectionAssert.AreEqual( new[] { "a" }, Names( model ) ) );
	}

	[TestMethod]
	public void APrefabThatIsNotThereIsAnError()
	{
		var made = Compile( [Node( "PrefabList", "", Prefab( "gone.vmdl_prefab" ) )] );
		StringAssert.Contains( made.Errors.Single(), "gone.vmdl_prefab" );
	}

	[TestMethod]
	public void WhatIsNotADocumentIsAnError()
	{
		using var content = new TestContent();
		StringAssert.Contains( content.Compile( content.Write( "a.vmdl", "nonsense" ) ).Messages.Single().Text, "Can't read the model document" );
	}

	[TestMethod]
	public void NodesKnowTheirList()
	{
		Assert.AreEqual( "PhysicsShapeList", new ModelNode( "PhysicsShapeBox", "", null ).List );
		Assert.AreEqual( "GameDataList", new ModelNode( "GenericGameData", "", null ).List );
		Assert.AreEqual( "BreakPieceList", new ModelNode( "BreakPieceExternal", "", null ).List );
		Assert.IsNull( new ModelNode( "Nothing", "", null ).List );
	}
}
