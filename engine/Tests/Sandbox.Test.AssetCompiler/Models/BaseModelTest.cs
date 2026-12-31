using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>Models based on another one, whose bones their animations are for.</summary>
[TestClass]
public class BaseModelTest
{
	const string Animations = "AnimationList";

	static string Idle => Node( Animations, "", Node( "EmptyAnim", "name = \"idle\"" ) );

	static string OwnBones => Node( "Skeleton", "", Bone( "own", "0, 0, 0", "0, 0, 0" ) );

	/// <summary>A compiled model with nothing but bones and morph controls.</summary>
	sealed class Compiled( string skeleton, params string[] controls ) : TypeCompiler
	{
		public override string Identifier => "TestModel";
		public override string Extension => "vmdl";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];

		public override void Compile( CompileContext context )
		{
			foreach ( var control in controls ) context.WriteBlock( "MRPH", new Kv3ObjectValue { { "m_FlexControllers", new Kv3ArrayValue( [new Kv3ObjectValue { { "m_szName", control } }] ) } } );
			context.WriteData( new Kv3ObjectValue { { "m_modelSkeleton", Kv3TextSerializer.ParseValue( skeleton ) } } );
		}
	}

	const string Skeleton = "{ m_boneName = [ \"root\", \"arm\" ] m_nParent = [ -1, 0 ] m_bonePosParent = [ [ 0, 0, 10 ], [ 5, 0, 0 ] ] m_boneRotParent = [ [ 0, 0, 0, 1 ], [ 0, 0, 1, 0 ] ] }";

	static CompileSession Compile( Compiled compiled, params string[] lists )
	{
		using var content = new TestContent();
		if ( compiled is not null ) content.Write( "base.vmdl_c", content.Compile( content.Write( "base.vmdl", "" ), null, compiled ).Outputs[^1].Data );
		return content.Compile( content.Write( "a.vmdl", Document( lists, "base_model_name = \"base.vmdl\"" ) ) );
	}

	static Dictionary<string, object> Block( CompileSession session, string name )
	{
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return (Dictionary<string, object>)Kv3.Read( ResourceFile.Read( session.Outputs[^1].Data ).Block( name ) );
	}

	static object[] BonesOf( CompileSession session ) => (object[])((Dictionary<string, object>)Block( session, "DATA" )["m_modelSkeleton"])["m_boneName"];

	[TestMethod]
	public void AnimationsAreForTheBonesOfTheBase()
	{
		var session = Compile( new( Skeleton ), OwnBones, Idle );
		CollectionAssert.AreEqual( new object[] { "root", "arm" }, BonesOf( session ) );
		var place = (object[])((object[])((Dictionary<string, object>)Block( session, "DATA" )["m_modelSkeleton"])["m_bonePosParent"])[1];
		Assert.AreEqual( 5f, Convert.ToSingle( place[0] ) );
	}

	[TestMethod]
	public void MeshesSayWhereTheBonesOfTheBaseAre()
	{
		static string[] Places( params string[] bones )
		{
			var mesh = Node( "RenderMeshList", "", Node( "RenderPrimitiveBox", "name = \"box\"\nparent_bone = \"arm\"" ) );
			var skeleton = (Dictionary<string, object>)Block( Compile( new( Skeleton ), Node( "Skeleton", "", bones ), mesh, Idle ), "DATA" )["m_modelSkeleton"];
			CollectionAssert.AreEqual( new object[] { "root", "arm" }, (object[])skeleton["m_boneName"] );
			return [.. ((object[])skeleton["m_bonePosParent"]).Select( x => string.Join( " ", ((object[])x).Select( y => Math.Round( Convert.ToSingle( y ), 3 ) + 0.0 ) ) )];
		}
		CollectionAssert.AreEqual( new[] { "0 0 20", "7 0 0" }, Places( Bone( "root", "0, 0, 20", "0, 0, 0", Bone( "arm", "7, 0, 0", "0, 0, 0" ) ) ) );

		// It's still on what the base has it on
		CollectionAssert.AreEqual( new[] { "0 0 10", "9 1 0" }, Places( Bone( "arm", "9, 1, 10", "0, 0, 0" ) ) );
	}

	[TestMethod]
	public void MorphControlsOfTheBaseComeFirst()
	{
		var controls = Node( "MorphControlList", "", Node( "MorphControl", "name = \"jaw\"" ), Node( "MorphControl", "name = \"brow\"" ) );
		var session = Compile( new( Skeleton, "smile", "Jaw", "smile" ), Idle, controls );
		var text = string.Join( " ", Strings( Block( session, "AGRP" ) ) );
		Assert.IsTrue( text.IndexOf( "smile" ) < text.IndexOf( "Jaw" ) && text.IndexOf( "Jaw" ) < text.IndexOf( "brow" ), text );
		Assert.IsFalse( text.Contains( "jaw" ), text );
	}

	static IEnumerable<string> Strings( object value ) => value switch
	{
		string text => [text],
		object[] list => list.SelectMany( Strings ),
		Dictionary<string, object> all => all.Values.SelectMany( Strings ),
		_ => [],
	};

	[TestMethod]
	public void WithoutAnimationsTheBaseIsOnlyNamed()
	{
		var info = (Dictionary<string, object>)Block( Compile( null ), "DATA" )["m_modelInfo"];
		StringAssert.Contains( (string)info["m_keyValueText"], "base_model_resource = resource:\"base.vmdl\"" );
	}

	[TestMethod]
	public void ABaseThatIsNotCompiledIsAnError()
	{
		var session = Compile( null, Idle );
		Assert.IsTrue( session.Failed );
		StringAssert.Contains( session.Messages.Single( x => x.Severity == CompileSeverity.Error ).Text, "base.vmdl" );
	}

	[TestMethod]
	[DataRow( "{ m_boneName = [ \"a\", \"b\" ] m_nParent = [ 1, -1 ] m_bonePosParent = [ [ 0, 0, 0 ], [ 0, 0, 0 ] ] m_boneRotParent = [ [ 0, 0, 0, 1 ], [ 0, 0, 0, 1 ] ] }", DisplayName = "A parent after its child" )]
	[DataRow( "{ m_boneName = [ \"a\", \"b\" ] m_nParent = [ -1, 0 ] m_bonePosParent = [ [ 0, 0, 0 ] ] m_boneRotParent = [ [ 0, 0, 0, 1 ] ] }", DisplayName = "A bone without a place" )]
	[DataRow( "{ m_boneName = [ \"a\" ] m_nParent = [ -1 ] m_bonePosParent = [ [ 0, 0 ] ] m_boneRotParent = [ [ 0, 0, 0, 1 ] ] }", DisplayName = "Half a place" )]
	public void ABrokenBaseIsAnError( string skeleton )
	{
		var session = Compile( new( skeleton ), Idle );
		Assert.IsTrue( session.Failed );
		StringAssert.StartsWith( session.Messages.Single( x => x.Severity == CompileSeverity.Error ).Text, "Can't read the base model base.vmdl" );
	}
}
