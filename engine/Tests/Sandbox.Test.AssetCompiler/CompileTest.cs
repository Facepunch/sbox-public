using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Resources;

namespace TestAssetCompiler;

/// <summary>What every compiler relies on: finding files, recording what was read, and writing the resource.</summary>
[TestClass]
public class CompileTest
{
	sealed class Probe( Action<CompileContext> compile, string extension = "probe" ) : TypeCompiler
	{
		public override string Identifier => "Compile_" + extension;
		public override string Extension => extension;
		public override IReadOnlyList<(string, uint)> Versions => [("Probe Version", 7)];
		public override void Compile( CompileContext context ) => compile( context );
	}

	static EditInfo Edit( ResourceFile file ) => EditInfo.Read( file.Block( "REDI" ) );

	[TestMethod]
	public void NamesHaveTheEnginesIds()
	{
		// As native compiled files have them
		Assert.AreEqual( 0xca43674e7b50f8d5, ResourceNames.Id( "models/citizen_clothes/hair/goatee/textures/goatee_cap.vmat" ) );
		Assert.AreEqual( 0xafd6a4e145e14186, ResourceNames.Id( "models/citizen_clothes/hair/legacy_hair/textures/hair_01_thick_02.vmat" ) );
		Assert.AreEqual( "models/a.b.vmdl", ResourceNames.Fix( "Models\\x/../A.b", "vmdl" ) );
		Assert.AreEqual( "models/a.vmdl", ResourceNames.Fix( "models/a.VMDL", "vmdl" ) );
		Assert.AreEqual( "models/a.vmdl", ResourceNames.Fix( "models/a.vmdl_c", "vmdl" ) );
		Assert.AreEqual( "data/a.thing", ResourceNames.Fix( "data/a.thing_c" ) );
		Assert.AreEqual( "models/a_c", ResourceNames.Fix( "models/a_c" ) );
		Assert.ThrowsException<ArgumentException>( () => ResourceNames.Fix( "models/a.vmat", "vmdl" ) );
		Assert.ThrowsException<ArgumentException>( () => ResourceNames.Fix( Path.GetFullPath( "models/a.vmdl" ) ) );
	}

	[TestMethod]
	public void FilesAreInTheInnermostFolder()
	{
		var root = Path.GetFullPath( "content" ).Replace( '\\', '/' );
		var mounts = new ContentMounts( [new( "core", $"{root}/core" ), new( "inner", $"{root}/core/inner" ), new( "again", $"{root}/core" )] );

		Assert.AreEqual( new ContentFile( $"{root}/core/a.txt", "again", "a.txt" ), mounts.Describe( $"{root}/core/a.txt" ), "The last mount of a folder has it" );
		Assert.AreEqual( new ContentFile( $"{root}/core/inner/a.txt", "inner", "a.txt" ), mounts.Describe( $"{root}/core/inner/a.txt" ) );
		Assert.AreEqual( new ContentFile( $"{root}/a.txt", null, $"{root}/a.txt" ), mounts.Describe( $"{root}/a.txt" ), "Outside them all" );
	}

	[TestMethod]
	public void RecordsWhatItRead()
	{
		using var content = new TestContent();
		content.Write( "a.txt", "core", "core" );
		content.Write( "a.txt", "game" );
		content.Write( "b.txt", "b", "core" );
		content.Write( "things/c.txt", "c" );
		var source = content.Write( "things/one.probe", "source" );
		content.Write( "things/one.probe.meta", """{ "guid": "c95defab-b968-4bbb-84b0-efb161fa8b7e" }""" );

		var file = content.Build( source, new Probe( context =>
		{
			Assert.AreEqual( "source", context.ReadSourceText() );
			Assert.AreEqual( "game", context.ReadInputText( "a.txt" ), "The last mount's file hides others" );
			Assert.AreEqual( "b", context.ReadInputText( "b.txt" ) );
			Assert.AreEqual( "c", context.ReadInputText( "./c.txt" ), "Beside the source" );
			Assert.IsNull( context.ReadInput( "missing.txt", true ) );
			Assert.AreEqual( "materials/x.vmat", context.AddReference( "Materials/X", "vmat" ) );
			context.ResourceVersion = 3;
			context.WriteData( new Kv3ObjectValue( [] ) { { "model", Kv3Format.Resource( "models/y.vmdl" ) } } );
			context.WriteBlock( "ABCD", [1, 2, 3] );
			context.Streaming.Write( [9, 9] );
		} ) );

		Assert.AreEqual( 3, file.ResourceVersion );
		CollectionAssert.AreEqual( new[] { "GUID", "RERL", "REDI", "DATA", "ABCD" }, file.Blocks.ToArray() );
		Assert.AreEqual( new Guid( "c95defab-b968-4bbb-84b0-efb161fa8b7e" ), new Guid( file.Block( "GUID" ) ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, file.Block( "ABCD" ).ToArray() );
		CollectionAssert.AreEqual( new byte[] { 9, 9 }, file.Data[file.HeaderSize..] );

		var edit = Edit( file );
		CollectionAssert.AreEquivalent( new[] { "a.txt game Exists", "b.txt core Exists", "missing.txt game Optional", "things/c.txt game Exists", "things/one.probe game Exists" },
			edit.Inputs.Select( x => $"{x.Path} {x.Mod} {x.Flags}" ).ToArray() );
		Assert.AreEqual( CompileSession.Checksum( "game"u8 ), edit.Inputs.Single( x => x.Path == "a.txt" ).Checksum );
		Assert.AreEqual( 7u, edit.Special.Single( x => x.Name == "Probe Version" ).Fingerprint );
		CollectionAssert.AreEqual( new[] { ("things/one.probe.meta", "game") }, edit.Related );
	}

	[TestMethod]
	public void ChildrenBelongToTheirParent()
	{
		using var content = new TestContent();
		content.Write( "shared.txt", "shared" );
		content.Write( "parent.probe", "parent" );
		var session = content.Compile( "parent.probe", null,
			new Probe( context => Assert.AreEqual( "made/child.kid", context.CompileChild( "made/Child.kid", "child"u8.ToArray(), ("scale", 2.5f, 1) ) ) ),
			new Probe( context =>
			{
				Assert.IsTrue( context.IsChild );
				Assert.AreEqual( "child", context.ReadSourceText() );
				Assert.AreEqual( 2.5f, context.Argument<float>( "scale" ) );
				context.ReadInput( "shared.txt" );
			}, "kid" ) );

		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		CollectionAssert.AreEqual( new[] { "made/child.kid_c", "parent.probe_c" }, session.Outputs.Select( x => x.Path ).ToArray() );

		var (child, parent) = (session.Outputs[0].Info, session.Outputs[1].Info);
		Assert.AreEqual( 0, child.Inputs.Count );
		Assert.AreEqual( "shared.txt", child.MoreInputs.Single().Path );
		CollectionAssert.Contains( parent.Inputs.Select( x => x.Path ).ToArray(), "shared.txt" );
		CollectionAssert.AreEqual( new[] { "made/child.kid" }, parent.Children );
		CollectionAssert.Contains( parent.Special.Select( x => x.Compiler ).ToArray(), "Compile_kid", "A new version of the child's compiler compiles the parent again" );
		Assert.AreEqual( ("IsChildResource", 1), child.Ints.Single() );
	}

	/// <summary>
	/// A decal's embedded texture is generated into another folder than the decal's, but the picture it can't find is one that
	/// would be beside the decal: the build looks there for it.
	/// </summary>
	[TestMethod]
	public void AFileAChildMissesWouldBeInItsParentsFolder()
	{
		using var content = new TestContent();
		content.Write( "parent.probe", "parent" );
		var session = content.Compile( "parent.probe", null,
			new Probe( context => context.CompileChild( content.FullPath( "made/child.kid", "core" ), "child"u8.ToArray() ) ),
			new Probe( context => Assert.IsNull( context.ReadInput( "later.png", optional: true ) ), "kid" ) );

		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		Assert.AreEqual( "core", session.Outputs[0].Mod );
		Assert.AreEqual( "game", session.Outputs[0].Info.MoreInputs.Single( x => x.Path == "later.png" ).Mod );
		Assert.AreEqual( "game", session.Outputs[1].Info.Inputs.Single( x => x.Path == "later.png" ).Mod );
	}

	[TestMethod]
	public void ReadsOtherAssetsCompiledFiles()
	{
		using var content = new TestContent();
		var other = content.Write( "other.thing", "" ).Replace( '\\', '/' );
		content.Write( "one.probe", "" );
		var probe = new Probe( context =>
		{
			Assert.IsNull( context.ReadCompiled( "missing.thing" ) );
			context.AddCompiledRead( "other.thing", orderOnly: true );
		} );

		var session = content.Compile( "one.probe", null, probe );
		Assert.IsNull( session.Reads[0].Compiled );
		Assert.AreEqual( new CompiledRead( other, null, true ), session.Reads[1] );
		var read = session.Outputs[0].Info.Inputs.Single( x => x.Path == "missing.thing_c" );
		Assert.AreEqual( InputFlags.Optional | InputFlags.Game, read.Flags );
	}

	[TestMethod]
	public void SaysWhatWentWrong()
	{
		using var content = new TestContent();
		content.Write( "one.probe", "" );
		var session = content.Compile( "one.probe", null, new Probe( context => context.ReadInput( "missing.txt" ) ) );
		Assert.IsTrue( session.Failed );
		Assert.AreEqual( 0, session.Outputs.Count );
		StringAssert.Contains( session.Messages.Single().Text, "missing.txt" );

		Assert.IsTrue( content.Compile( "one.unknown" ).Failed );
	}

	[TestMethod]
	public void CompilesGenericData()
	{
		using var content = new TestContent();
		content.Write( "one.vdata", """
			<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
			{ generic_data_type = "Test" model = resource:"Models\\A.vmdl" }
			""" );
		var file = content.Build( "one.vdata" );
		var data = (Dictionary<string, object>)Kv3.Read( file.Block( "DATA" ) );
		Assert.AreEqual( "models/a.vmdl", data["model"] );
		Assert.AreEqual( ("generic_data_type", "Test"), Edit( file ).Strings.Single() );
		Assert.IsTrue( file.Has( "RERL" ) );

		content.Write( "two.vdata", "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n{ }" );
		Assert.IsTrue( content.Compile( "two.vdata" ).Failed );
	}
}
