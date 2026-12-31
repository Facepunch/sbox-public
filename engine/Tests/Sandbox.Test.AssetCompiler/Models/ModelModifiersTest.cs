using Sandbox;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Models;
using Sandbox.ModelDoc.Schema;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>What changes a whole model at once.</summary>
[TestClass]
public class ModelModifiersTest
{
	static string Modifiers( params string[] nodes ) => Node( "ModelModifierList", "", nodes );

	static string Scale( float scale, string members = "" ) => Node( "ModelModifier_ScaleAndMirror", $"scale = {scale}\n{members}" );

	static readonly string box = Node( "RenderMeshList", "", Node( "RenderPrimitiveBox", "name = \"box\"\norigin = [ 5, 0, 0 ]\ndimensions = [ 2, 4, 6 ]" ) );

	static BBox BoundsOf( ModelContents model ) => BBox.FromPoints( model.Meshes.Values.Single().Mesh.Positions );

	static void AreEqual( Vector3 expected, Vector3 actual ) => Assert.IsTrue( expected.AlmostEqual( actual, 0.001f ), $"{actual}, not {expected}" );

	[TestMethod]
	public void ScalingIsForEverythingInTheModel()
	{
		var attachments = Node( "AttachmentList", "", Node( "Attachment", "name = \"on\"\nparent_bone = \"arm\"\nrelative_origin = [ 1, 0, 0 ]" ), Node( "Attachment", "name = \"free\"\nrelative_origin = [ 1, 2, 3 ]" ) );
		var hitboxes = Node( "HitboxSetList", "", Node( "HitboxSet", "name = \"default\"", Node( "HitboxSphere", "parent_bone = \"arm\"\ncenter = [ 1, 2, 3 ]\nradius = 4" ) ) );
		Compile( [Bones, box, attachments, hitboxes, Modifiers( Scale( 2 ) )], look: model =>
		{
			AreEqual( new( 8, -4, -6 ), BoundsOf( model ).Mins );
			AreEqual( new( 12, 4, 6 ), BoundsOf( model ).Maxs );
			AreEqual( new( 20, 0, 20 ), model.Bones.Find( "arm" ).World.Position );
			AreEqual( new( 2, 0, 0 ), model.Document.Find( ModelDocNamespace.Attachment, "on" ).Data.GetVector3( "relative_origin" ) );
			AreEqual( new( 2, 4, 6 ), model.Document.Find( ModelDocNamespace.Attachment, "free" ).Data.GetVector3( "relative_origin" ) );
			var sphere = model.Document.In( "HitboxSetList", "HitboxSphere" ).Single().Data;
			AreEqual( new( 2, 4, 6 ), sphere.GetVector3( "center" ) );
			Assert.AreEqual( 8f, sphere.GetFloat( "radius" ) );
		} );
	}

	[TestMethod]
	public void MirroringKeepsTheOutsideOut()
	{
		Compile( [box, Modifiers( Scale( 1, "mirror_x = true" ) )], look: model =>
		{
			AreEqual( new( -6, -2, -3 ), BoundsOf( model ).Mins );

			// Every face still looks away from the middle
			var mesh = model.Meshes.Values.Single().Mesh;
			for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
			{
				var (a, b, c) = (mesh.Positions[mesh.Corners[first]], mesh.Positions[mesh.Corners[first + 1]], mesh.Positions[mesh.Corners[first + 2]]);
				Assert.IsTrue( Vector3.Dot( Vector3.Cross( b - a, c - a ), a - BoundsOf( model ).Center ) > 0 );
			}
		} );
	}

	[TestMethod]
	public void WhatIsOnABoneMovesWithIt()
	{
		var attachments = Node( "AttachmentList", "", Node( "Attachment", "name = \"on\"\nparent_bone = \"arm\"\nrelative_origin = [ 1, 0, 0 ]" ), Node( "Attachment", "name = \"free\"" ) );
		Compile( [Bones, box, attachments, Modifiers( Node( "ModelModifier_Translate", "translation = [ 1, 2, 3 ]" ) )], look: model =>
		{
			AreEqual( new( 5, 0, 0 ), BoundsOf( model ).Center - new Vector3( 1, 2, 3 ) );
			AreEqual( new( 1, 2, 13 ), model.Bones.Find( "root" ).World.Position );
			AreEqual( new( 10, 0, 0 ), model.Bones.Find( "arm" ).Local.Position );
			AreEqual( new( 1, 0, 0 ), model.Document.Find( ModelDocNamespace.Attachment, "on" ).Data.GetVector3( "relative_origin" ) );
			AreEqual( new( 1, 2, 3 ), model.Document.Find( ModelDocNamespace.Attachment, "free" ).Data.GetVector3( "relative_origin" ) );
		} );
	}

	[TestMethod]
	public void RenamedBonesAreRenamedWhereverTheyAreNamed()
	{
		var attachments = Node( "AttachmentList", "", Node( "Attachment", "name = \"on\"\nparent_bone = \"ARM\"" ) );
		var made = Compile( [Bones, attachments, Modifiers( Node( "RenameBone", "original_bone_name = \"arm\"\nnew_bone_name = \"wing\"" ) )], look: model =>
		{
			Assert.IsNull( model.Bones.Find( "arm" ) );
			Assert.AreEqual( "wing", model.Bones.Find( "hand" ).Parent.Name );
			Assert.AreEqual( "wing", model.Document.Find( ModelDocNamespace.Attachment, "on" ).Data.GetString( "parent_bone" ) );
			Assert.AreEqual( "wing", model.NewNames["arm"] );
		} );
		Assert.AreEqual( 0, made.Errors.Count );
	}

	[TestMethod]
	[DataRow( "arm", "hand", "as there's a bone called that" )]
	[DataRow( "arm", "arm", "are the same" )]
	[DataRow( "leg", "foot", "There's no bone called" )]
	[DataRow( "arm", "", "is empty" )]
	public void NamesThatCannotBeGivenAreErrors( string from, string to, string error )
	{
		var made = Compile( [Bones, Modifiers( Node( "RenameBone", $"original_bone_name = \"{from}\"\nnew_bone_name = \"{to}\"" ) )] );
		StringAssert.Contains( made.Errors.Single(), error );
	}
}
