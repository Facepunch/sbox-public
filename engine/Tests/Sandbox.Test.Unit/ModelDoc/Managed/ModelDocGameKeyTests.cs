using Editor;
using Sandbox.ModelDoc.Editing;
using System;
using System.Linq;

namespace ModelDocManagedTests;

/// <summary>
/// Game keys are free-form KV3, so everything the sheet shows about them - labels, help, whether a key is
/// relevant at all - comes from whatever the caller knows about the class. These cover that plumbing.
/// </summary>
[TestClass]
public class ModelDocGameKeyTests
{
	private static Kv3ObjectValue Keys( params (string Name, Kv3Value Value)[] members )
	{
		var value = new Kv3ObjectValue();

		foreach ( var member in members )
			value.Members.Add( new Kv3Member( member.Name, member.Value ) );

		return value;
	}

	/// <summary>
	/// A key missing from a model deserializes to the class initializer, so the default a game data class
	/// reports has to be that same value - offering a type zero would write a different model.
	/// </summary>
	[TestMethod]
	public void GameDataDefaultsComeFromTheClassNotTheTypeZero()
	{
		var mapClass = ModelDocParser.ParseType( typeof( Sandbox.ModelEditor.Nodes.ModelPropData ) );

		Assert.AreEqual( true, mapClass.Variables.Single( x => x.Name == "bakelighting" ).DefaultValue );
		Assert.AreEqual( -1f, Convert.ToSingle( mapClass.Variables.Single( x => x.Name == "health" ).DefaultValue ) );
		Assert.AreEqual( false, mapClass.Variables.Single( x => x.Name == "flammable" ).DefaultValue );
	}

	[TestMethod]
	public void DescribedMembersTakeTheirLabelAndHelpFromTheCaller()
	{
		var keys = Keys( ("bakelighting", new Kv3BooleanValue( true )) );

		var target = new ModelDocKv3Object( keys, () => { },
			describe: name => name == "bakelighting"
				? new ModelDocKv3MemberInfo( "Bake Lighting As Static Prop", "Bakes lighting.", "Lighting" )
				: null );

		var property = target.GetProperty( "bakelighting" );

		Assert.AreEqual( "Bake Lighting As Static Prop", property.DisplayName );
		Assert.AreEqual( "Bakes lighting.", property.Description );
		Assert.AreEqual( "Lighting", property.GroupName );
	}

	[TestMethod]
	public void DeclaredMembersAreOfferedAtTheirDefaultAndOnlyWrittenWhenEdited()
	{
		var keys = Keys( ("health", new Kv3DoubleValue( 1 )) );

		var target = new ModelDocKv3Object( keys, () => { },
			declared: [new ModelDocKv3DeclaredMember( "flammable", new Kv3BooleanValue( false ) )] );

		var property = target.GetProperty( "flammable" );

		Assert.IsNotNull( property );
		Assert.IsFalse( property.GetValue<bool>() );
		Assert.IsFalse( keys.Members.Any( x => x.Name == "flammable" ) );

		property.SetValue( true );

		Assert.IsTrue( keys.Members.Single( x => x.Name == "flammable" ).Value is Kv3BooleanValue { Value: true } );
	}

	[TestMethod]
	public void ConditionalAttributesHideAKeyUntilTheKeyItDependsOnIsSet()
	{
		var keys = Keys(
			("explosive", new Kv3BooleanValue( false )),
			("explosive_radius", new Kv3DoubleValue( -1 )) );

		var target = new ModelDocKv3Object( keys, () => { },
			describe: name => name == "explosive_radius"
				? new ModelDocKv3MemberInfo( "Radius", "", "", [new ShowIfAttribute( "explosive", true )] )
				: null );

		var radius = target.GetProperty( "explosive_radius" );

		Assert.IsFalse( radius.ShouldShow() );

		target.GetProperty( "explosive" ).SetValue( true );

		Assert.IsTrue( radius.ShouldShow() );
	}
}
