using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ModelDocUpgradeTests;

[TestClass]
public class ModelDocUpgraderTests
{
	private const string EncodingGuid = "e21c7f3c-8a33-41c5-9977-a76d3a32aa0d";

	[TestMethod]
	public void FormatTableMatchesNativeDefinitions()
	{
		var expectedGuids = new[]
		{
			"f9448685-4073-448f-9941-85b98b5bc222",
			"58ca5db2-6eb9-48a2-906e-0c2270413351",
			"ee125775-3f94-48f8-8cef-4f3ce75fec5c",
			"ac48daac-562e-4e83-9596-30fb51a48947",
			"5174cee4-88fa-4104-b1b9-b9f309e5c9b1",
			"a2858606-7ee8-45be-81e3-3ef994cf363e",
			"ed1c5641-541e-41b8-b14a-8a78f956c261",
			"cb911b98-4ae6-4d2f-86d6-fb0751140e0d",
			"75b2b57b-8ec5-45ed-a47b-59494e3f8305",
			"56337462-c0bc-4724-b5d6-f553dc63bf25",
			"cc43752f-597f-4905-8c6e-d20977542710",
			"15dca431-479f-4091-a79a-872cf068fd97",
			"4e2cff06-0dad-49d6-a7d8-fa1858788f58",
			"3fabfdcc-b703-4f0e-a1d0-6da428ed5b90",
			"738d5e17-c86a-4520-b5ad-865484100d16",
			"35a38285-d204-4a45-ba2b-bd07f493e7ee",
			"4ca6466b-7772-4563-b05a-1f2418d2b942",
			"9361eddc-f0e5-4e77-820a-4377660dc185",
			"d7af592e-6602-46cd-b5ea-04f1c9ba895c",
			"3dcd8cce-494b-46b1-994e-f9c0b9b4199d",
			"ff36e3dc-9222-440b-a4d0-cfb87126ab1f",
			"75d8e8b6-703f-4717-a1ee-6d587234faff",
			"2fc77039-1146-4b2d-884b-dd8799587c28",
			"256c8bff-db7c-48ea-a9dc-cc1b82918c7e",
			"3cc602c9-066f-48ec-92c4-b105a643953a",
			"977bd982-f70b-457e-8516-ef7c879a50f9",
			"d5f71194-b221-4b76-849e-88b30726789a",
			"25f96eb5-e3f1-43b5-83b9-56cd5d58dfe6",
			"fb63b6ca-f435-4aa0-a2c7-c66ddc651dca",
			"3cec427c-1b0e-4d48-a90a-0436f33a6041",
			"8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1"
		};

		Assert.AreEqual( 31, ModelDocFormats.All.Count );
		Assert.AreEqual( 30, ModelDocFormats.CurrentVersion );
		Assert.AreEqual( "modeldoc30", ModelDocFormats.Current.Name );

		for ( var version = 0; version <= 30; version++ )
		{
			var format = ModelDocFormats.GetByVersion( version );
			Assert.AreEqual( $"modeldoc{version}", format.Name );
			Assert.AreEqual( expectedGuids[version], format.Guid.ToString( "D", CultureInfo.InvariantCulture ) );
		}
	}

	[DataTestMethod]
	[DynamicData( nameof( SingleStepTransitionVersions ), DynamicDataSourceType.Method )]
	public void UpgradesEveryNativeTransition( int fromVersion )
	{
		var document = CreateBaseDocument( fromVersion );
		ConfigureTransitionFixture( fromVersion, document );

		ModelDocUpgrader.UpgradeToVersion( document, fromVersion + 1 );

		var expectedFormat = ModelDocFormats.GetByVersion( fromVersion + 1 );
		Assert.AreEqual( expectedFormat.Name, document.Header.FormatName );
		Assert.AreEqual( expectedFormat.Guid.ToString( "D" ), document.Header.FormatVersion );

		AssertTransitionResult( fromVersion, document );
	}

	[DataTestMethod]
	[DynamicData( nameof( RepresentativeEarlyVersions ), DynamicDataSourceType.Method )]
	public void UpgradesRepresentativeEarlyVersionsToCurrent( int fromVersion )
	{
		var document = CreateBaseDocument( fromVersion );
		ConfigureRepresentativeFixture( fromVersion, document );

		ModelDocUpgrader.UpgradeToCurrent( document );

		Assert.AreEqual( ModelDocFormats.Current.Name, document.Header.FormatName );
		Assert.AreEqual( ModelDocFormats.Current.Guid.ToString( "D" ), document.Header.FormatVersion );

		switch ( fromVersion )
		{
			case 0:
				{
					Assert.IsNotNull( FindRootChildByClass( document, "CommandProcedureList" ) );
					break;
				}
			case 12:
				{
					Assert.IsNull( FindNodeByClass( document.Root, "ClothShapeList" ) );
					break;
				}
			case 22:
				{
					Assert.IsNotNull( FindRootChildByClass( document, "IKData" ) );
					break;
				}
		}
	}

	[TestMethod]
	public void PreservesUnknownKeysAndOrderForUntouchedNodes()
	{
		var document = CreateBaseDocument( 0 );
		var custom = CreateClassNode( "CustomUnchanged",
			("first", new Kv3IntValue( 1 )),
			("second", new Kv3StringValue( "value" )),
			("third", Obj( ("nested", new Kv3DoubleValue( 2.5 )) )) );
		GetRootChildren( document ).Values.Add( custom );

		ModelDocUpgrader.UpgradeToCurrent( document );

		var upgraded = FindNodeByClass( document.Root, "CustomUnchanged" );
		Assert.IsNotNull( upgraded );
		CollectionAssert.AreEqual( new[] { "_class", "first", "second", "third" }, upgraded.Members.Select( x => x.Name ).ToArray() );
		Assert.AreEqual( 1L, ((Kv3IntValue)GetMember( upgraded, "first" ).Value).Value );
		Assert.AreEqual( "value", ((Kv3StringValue)GetMember( upgraded, "second" ).Value).Value );
	}

	[TestMethod]
	public void UpgradingCurrentFormatIsIdempotent()
	{
		var document = CreateBaseDocument( 30 );
		GetRootChildren( document ).Values.Add( CreateClassNode( "KeepNode", ("flag", new Kv3BooleanValue( true )) ) );
		var baseline = CloneDocument( document );

		ModelDocUpgrader.UpgradeToCurrent( document );

		Assert.IsTrue( baseline.SemanticEquals( document ) );
	}

	[TestMethod]
	public void UpgradingOlderDocumentTwiceIsStable()
	{
		var document = CreateBaseDocument( 19 );
		ConfigureTransitionFixture( 19, document );

		ModelDocUpgrader.UpgradeToCurrent( document );
		var baseline = CloneDocument( document );
		ModelDocUpgrader.UpgradeToCurrent( document );

		Assert.IsTrue( baseline.SemanticEquals( document ) );
	}

	[TestMethod]
	public void ThrowsForUnsupportedNonModelDocFormat()
	{
		var root = (Kv3ObjectValue)CreateBaseDocument( 30 ).Root;
		var document = new Kv3Document(
			new Kv3Header( "text", EncodingGuid, "generic", Guid.NewGuid().ToString( "D" ) ),
			root );

		Assert.ThrowsException<ModelDocUpgradeException>( () => ModelDocUpgrader.UpgradeToCurrent( document ) );
	}

	[TestMethod]
	public void OnlyTheGuidSaysWhichFormatItIs()
	{
		foreach ( var name in new[] { "modeldoc5", "generic" } )
		{
			var header = new Kv3Header( "text", EncodingGuid, name, ModelDocFormats.GetByVersion( 4 ).Guid.ToString( "D" ) );
			Assert.AreEqual( 4, ModelDocFormats.ResolveFromHeader( header ).Version );

			var document = ModelDocUpgrader.UpgradeToCurrent( new Kv3Document( header, CreateBaseDocument( 4 ).Root ) );
			Assert.AreEqual( ModelDocFormats.Current.Name, document.Header.FormatName );
			Assert.AreEqual( ModelDocFormats.Current, ModelDocFormats.ResolveFromHeader( document.Header ) );
		}
	}

	[TestMethod]
	public void ThrowsForMalformedStructureWhenAnimationListIsMissing()
	{
		var document = CreateBaseDocument( 4 );
		var sequenceMarkupList = CreateClassNode( "SequenceMarkupList",
			("children", Arr( CreateClassNode( "SequenceMarkup", ("name", new Kv3StringValue( "walk" )) ) )) );
		GetRootChildren( document ).Values.Add( sequenceMarkupList );

		Assert.ThrowsException<ModelDocUpgradeException>( () => ModelDocUpgrader.UpgradeToVersion( document, 5 ) );
	}

	[TestMethod]
	public void ThrowsForMissingRootNodeWhenSingletonConversionRuns()
	{
		var format = ModelDocFormats.GetByVersion( 26 );
		var malformedRoot = new Kv3ObjectValue();
		var document = new Kv3Document(
			new Kv3Header( "text", EncodingGuid, format.Name, format.Guid.ToString( "D" ) ),
			malformedRoot );

		Assert.ThrowsException<ModelDocUpgradeException>( () => ModelDocUpgrader.UpgradeToVersion( document, 27 ) );
	}

	[TestMethod]
	public void Fmt16BoolConversionMatchesNativeStringRules()
	{
		var cases = new (string Input, bool Expected)[]
		{
			( "true", true ),
			( "FALSE", false ),
			( "true ", false ),
			( " 1", true ),
			( "0x2", true ),
			( "abc", false )
		};

		foreach ( var @case in cases )
		{
			var document = CreateBaseDocument( 15 );
			GetRootChildren( document ).Values.Add(
				CreateClassNode( "BreakCommand",
					("game_class", new Kv3StringValue( "break_create_joint_revolute" )),
					("game_keys", Obj( ("enable_limit", new Kv3StringValue( @case.Input )) )) ) );

			ModelDocUpgrader.UpgradeToVersion( document, 16 );

			var breakCommand = FindNodeByClass( document.Root, "BreakCommand" );
			var gameKeys = GetObjectMember( breakCommand, "game_keys" );
			var member = GetMember( gameKeys, "enable_limit" );
			Assert.IsInstanceOfType( member.Value, typeof( Kv3BooleanValue ), $"Input '{@case.Input}' should convert to bool." );
			Assert.AreEqual( @case.Expected, ((Kv3BooleanValue)member.Value).Value, $"Input '{@case.Input}' mismatch." );
		}
	}

	[TestMethod]
	public void Fmt16IntConversionMatchesNativeStringRules()
	{
		var cases = new (string Input, Type ExpectedType, long ExpectedSigned, ulong ExpectedUnsigned)[]
		{
			( "-17", typeof( Kv3IntValue ), -17, 0 ),
			( "0x10", typeof( Kv3IntValue ), 16, 0 ),
			( "'A'", typeof( Kv3IntValue ), 65, 0 ),
			( "+ 7", typeof( Kv3IntValue ), 7, 0 ),
			( "1e2", typeof( Kv3IntValue ), 1, 0 ),
			( "9223372036854775808", typeof( Kv3UIntValue ), 0, 9223372036854775808UL )
		};

		foreach ( var @case in cases )
		{
			var document = CreateBaseDocument( 15 );
			GetRootChildren( document ).Values.Add(
				CreateClassNode( "GenericGameData",
					("game_class", new Kv3StringValue( "prop_data" )),
					("game_keys", Obj( ("breakable_count", new Kv3StringValue( @case.Input )) )) ) );

			ModelDocUpgrader.UpgradeToVersion( document, 16 );

			var gameData = FindNodeByClass( document.Root, "GenericGameData" );
			var gameKeys = GetObjectMember( gameData, "game_keys" );
			var member = GetMember( gameKeys, "breakable_count" );
			Assert.IsInstanceOfType( member.Value, @case.ExpectedType, $"Input '{@case.Input}' converted to wrong numeric type." );

			if ( member.Value is Kv3IntValue signed )
			{
				Assert.AreEqual( @case.ExpectedSigned, signed.Value, $"Input '{@case.Input}' signed mismatch." );
			}
			else
			{
				Assert.AreEqual( @case.ExpectedUnsigned, ((Kv3UIntValue)member.Value).Value, $"Input '{@case.Input}' unsigned mismatch." );
			}
		}
	}

	[TestMethod]
	public void Fmt16FloatConversionMatchesNativeStringRules()
	{
		var cases = new (string Input, double Expected, bool IsNaN, bool IsPositiveInfinity, bool IsNegativeInfinity)[]
		{
			( "1e2", 100.0, false, false, false ),
			( "1E2", 1.0, false, false, false ),
			( "0x10", 16.0, false, false, false ),
			( "abc", 0.0, false, false, false ),
			( "nan", 0.0, true, false, false ),
			( "INF", 0.0, false, true, false ),
			( "-inf", 0.0, false, false, true )
		};

		foreach ( var @case in cases )
		{
			var document = CreateBaseDocument( 15 );
			GetRootChildren( document ).Values.Add(
				CreateClassNode( "BreakCommand",
					("game_class", new Kv3StringValue( "break_uniform_burst" )),
					("game_keys", Obj( ("burst_scale", new Kv3StringValue( @case.Input )) )) ) );

			ModelDocUpgrader.UpgradeToVersion( document, 16 );

			var breakCommand = FindNodeByClass( document.Root, "BreakCommand" );
			var gameKeys = GetObjectMember( breakCommand, "game_keys" );
			var member = GetMember( gameKeys, "burst_scale" );
			Assert.IsInstanceOfType( member.Value, typeof( Kv3DoubleValue ) );
			var actual = ((Kv3DoubleValue)member.Value).Value;

			if ( @case.IsNaN )
			{
				Assert.IsTrue( double.IsNaN( actual ), $"Input '{@case.Input}' expected NaN." );
			}
			else if ( @case.IsPositiveInfinity )
			{
				Assert.IsTrue( double.IsPositiveInfinity( actual ), $"Input '{@case.Input}' expected +inf." );
			}
			else if ( @case.IsNegativeInfinity )
			{
				Assert.IsTrue( double.IsNegativeInfinity( actual ), $"Input '{@case.Input}' expected -inf." );
			}
			else
			{
				Assert.AreEqual( @case.Expected, actual, 0.0001, $"Input '{@case.Input}' mismatch." );
			}
		}
	}

	[TestMethod]
	public void Fmt16Float3ConversionUsesNativeSpaceDelimiterOnly()
	{
		var document = CreateBaseDocument( 15 );
		GetRootChildren( document ).Values.Add(
			CreateClassNode( "BreakCommand",
				("game_class", new Kv3StringValue( "break_create_joint_revolute" )),
				("game_keys", Obj( ("anchor_position", new Kv3StringValue( "1\t2 3" )) )) ) );

		ModelDocUpgrader.UpgradeToVersion( document, 16 );

		var breakCommand = FindNodeByClass( document.Root, "BreakCommand" );
		var gameKeys = GetObjectMember( breakCommand, "game_keys" );
		var values = GetFloatArray( gameKeys, "anchor_position" );
		CollectionAssert.AreEqual( new[] { 1.0, 3.0, 0.0 }, values );
	}

	[TestMethod]
	public void Fmt16UsesPercentGStringificationBeforeReparse()
	{
		var document = CreateBaseDocument( 15 );
		GetRootChildren( document ).Values.Add(
			CreateClassNode( "GenericGameData",
				("game_class", new Kv3StringValue( "prop_data" )),
				("game_keys", Obj( ("breakable_count", new Kv3DoubleValue( 1234567.89 )) )) ) );

		ModelDocUpgrader.UpgradeToVersion( document, 16 );

		var gameData = FindNodeByClass( document.Root, "GenericGameData" );
		var gameKeys = GetObjectMember( gameData, "game_keys" );
		var member = GetMember( gameKeys, "breakable_count" );
		Assert.IsInstanceOfType( member.Value, typeof( Kv3IntValue ) );
		Assert.AreEqual( 1L, ((Kv3IntValue)member.Value).Value );
	}

	[TestMethod]
	public void V12ToV13VectorCopyMatchesGetMemberVectorOutOverload()
	{
		var document = CreateBaseDocument( 12 );
		GetRootChildren( document ).Values.Add(
			CreateClassNode( "PhysicsShapeCapsule",
				("name", new Kv3StringValue( "capsule" )),
				("parent_bone", new Kv3StringValue( "spine" )),
				("cloth_collide", new Kv3BooleanValue( true )),
				("radius", new Kv3DoubleValue( 2 )),
				("point0", new Kv3StringValue( "1\t2 3" )),
				("point1", new Kv3StringValue( "8 9" )) ) );

		ModelDocUpgrader.UpgradeToVersion( document, 13 );

		var clothList = FindRootChildByClass( document, "ClothShapeList" );
		Assert.IsNotNull( clothList );
		var clothShape = (Kv3ObjectValue)GetArrayMember( clothList, "children" ).Values[0];
		CollectionAssert.AreEqual( new[] { 1.0, 3.0, 0.0 }, GetFloatArray( clothShape, "point0" ) );
		CollectionAssert.AreEqual( new[] { 8.0, 9.0, 0.0 }, GetFloatArray( clothShape, "point1" ) );
	}

	[TestMethod]
	public void V26ToV27VectorQAngleCopyMatchesDefaultOverloadFallback()
	{
		var document = CreateBaseDocument( 26 );
		var preset = CreateClassNode( "PreviewPreset",
			("name", new Kv3StringValue( "preview" )),
			("children", Arr(
				CreateClassNode( "PreviewAttachmentModel",
					("name", new Kv3StringValue( "attach" )),
					("model_name", new Kv3StringValue( "models/attach.vmdl" )),
					("attach_point", new Kv3StringValue( "hand" )),
					("use_additional_offset", new Kv3BooleanValue( true )),
					("relative_origin", new Kv3StringValue( "1 2" )),
					("relative_angles", new Kv3StringValue( "7\t8 9" )) ) )) );
		GetRootChildren( document ).Values.Add( CreateClassNode( "PreviewPresetList", ("children", Arr( preset )) ) );

		ModelDocUpgrader.UpgradeToVersion( document, 27 );

		var dynamicConfigList = FindRootChildByClass( document, "DynamicConfigList" );
		Assert.IsNotNull( dynamicConfigList );
		var config = (Kv3ObjectValue)GetArrayMember( dynamicConfigList, "children" ).Values[0];
		var attached = (Kv3ObjectValue)GetArrayMember( config, "children" ).Values[0];
		CollectionAssert.AreEqual( new[] { 0.0, 0.0, 0.0 }, GetFloatArray( attached, "relative_origin" ) );
		CollectionAssert.AreEqual( new[] { 0.0, 0.0, 0.0 }, GetFloatArray( attached, "relative_angles" ) );
	}

	public static IEnumerable<object[]> SingleStepTransitionVersions()
	{
		for ( var version = 0; version < 30; version++ )
		{
			yield return [version];
		}
	}

	public static IEnumerable<object[]> RepresentativeEarlyVersions()
	{
		yield return [0];
		yield return [12];
		yield return [22];
	}

	private static void ConfigureRepresentativeFixture( int fromVersion, Kv3Document document )
	{
		switch ( fromVersion )
		{
			case 0:
				ConfigureTransitionFixture( 0, document );
				break;
			case 12:
				ConfigureTransitionFixture( 12, document );
				break;
			case 22:
				ConfigureTransitionFixture( 22, document );
				break;
		}
	}

	private static void ConfigureTransitionFixture( int fromVersion, Kv3Document document )
	{
		var rootChildren = GetRootChildren( document );

		switch ( fromVersion )
		{
			case 0:
				{
					rootChildren.Values.Add( CreateClassNode( "CommandProcedure", ("name", new Kv3StringValue( "proc_a" )) ) );
					rootChildren.Values.Add( CreateClassNode( "UntouchedRootChild", ("marker", new Kv3StringValue( "v0" )) ) );
					break;
				}
			case 1:
				{
					rootChildren.Values.Add( CreateClassNode( "PhysicsShapeSphere",
						("marker", new Kv3StringValue( "v1" )),
						("surface_prop", new Kv3StringValue( "" )),
						("collision_prop", new Kv3StringValue( "" )) ) );
					break;
				}
			case 2:
				{
					rootChildren.Values.Add( CreateClassNode( "Animation",
						("marker", new Kv3StringValue( "v2" )),
						("loop", new Kv3StringValue( "single" )) ) );
					break;
				}
			case 3:
				{
					rootChildren.Values.Add( CreateClassNode( "PhysicsFileReference", ("marker", new Kv3StringValue( "v3" )) ) );
					break;
				}
			case 4:
				{
					var animationList = CreateClassNode( "AnimationList",
						("children", Arr( CreateClassNode( "AnimFile", ("name", new Kv3StringValue( "existing" )) ) )) );
					var sequenceMarkupList = CreateClassNode( "SequenceMarkupList",
						("children", Arr( CreateClassNode( "SequenceMarkup",
							("name", new Kv3StringValue( "markup" )),
							("marker", new Kv3StringValue( "v4" )) ) )) );
					rootChildren.Values.Add( animationList );
					rootChildren.Values.Add( sequenceMarkupList );
					break;
				}
			case 5:
				{
					rootChildren.Values.Add( CreateClassNode( "AnimFile",
						("marker", new Kv3StringValue( "v5_file" )),
						("name", new Kv3StringValue( "idle" )),
						("sequence_name", new Kv3StringValue( "" )) ) );
					rootChildren.Values.Add( CreateClassNode( "Anim",
						("marker", new Kv3StringValue( "v5_anim" )),
						("sequence_name", new Kv3StringValue( "run" )) ) );
					rootChildren.Values.Add( CreateClassNode( "AnimProxy",
						("marker", new Kv3StringValue( "v5_proxy" )),
						("sequence_name", new Kv3StringValue( "proxy" )) ) );
					break;
				}
			case 6:
				{
					var animationList = CreateClassNode( "AnimationList",
						("children", Arr( CreateClassNode( "AnimFile", ("name", new Kv3StringValue( "existing" )) ) )) );
					var blendList = CreateClassNode( "BlendList",
						("children", Arr( CreateClassNode( "BlendChild", ("marker", new Kv3StringValue( "v6" )) ) )) );
					rootChildren.Values.Add( animationList );
					rootChildren.Values.Add( blendList );
					break;
				}
			case 7:
				{
					rootChildren.Values.Add( CreateClassNode( "AnimFile",
						("marker", new Kv3StringValue( "v7" )),
						("anim_name", new Kv3StringValue( "idle" )) ) );
					break;
				}
			case 8:
				{
					rootChildren.Values.Add( CreateClassNode( "AnimFile",
						("name", new Kv3StringValue( "A" )),
						("source_filename", new Kv3StringValue( "a.anim" )) ) );
					rootChildren.Values.Add( CreateClassNode( "AnimFile",
						("name", new Kv3StringValue( "B" )),
						("source_filename", new Kv3StringValue( "b.anim" )) ) );
					rootChildren.Values.Add( CreateClassNode( "AnimDelta",
						("marker", new Kv3StringValue( "v8_delta" )),
						("anim_name_a", new Kv3StringValue( "A" )),
						("anim_name_b", new Kv3StringValue( "B" )),
						("composite", new Kv3BooleanValue( true )) ) );
					break;
				}
			case 9:
				{
					rootChildren.Values.Add( CreateClassNode( "PhysicsFile", ("marker", new Kv3StringValue( "v9" )) ) );
					break;
				}
			case 10:
				{
					rootChildren.Values.Add( CreateClassNode( "Align", ("marker", new Kv3StringValue( "v10" )) ) );
					break;
				}
			case 11:
				{
					rootChildren.Values.Add( CreateClassNode( "PhysicsFile",
						("marker", new Kv3StringValue( "v11" )),
						("shapeType", new Kv3StringValue( "MeSh" )),
						("faceMergeAngle", new Kv3DoubleValue( 20 )),
						("maxVerticesPerHull", new Kv3IntValue( 12 )) ) );
					break;
				}
			case 12:
				{
					rootChildren.Values.Add( CreateClassNode( "PhysicsShapeCapsule",
						("marker", new Kv3StringValue( "v12_capsule" )),
						("name", new Kv3StringValue( "capsule" )),
						("parent_bone", new Kv3StringValue( "spine" )),
						("cloth_collide", new Kv3BooleanValue( true )),
						("cloth_collision_layer0", new Kv3BooleanValue( true )),
						("cloth_collision_layer1", new Kv3BooleanValue( false )),
						("cloth_collision_layer2", new Kv3BooleanValue( true )),
						("cloth_collision_layer3", new Kv3BooleanValue( false )),
						("radius", new Kv3DoubleValue( 2 )),
						("point0", Float3( 1, 2, 3 )),
						("point1", Float3( 4, 5, 6 )) ) );
					rootChildren.Values.Add( CreateClassNode( "PhysicsBodyMarkup",
						("marker", new Kv3StringValue( "v12_markup" )),
						("body_type", new Kv3StringValue( "legacy" )) ) );
					break;
				}
			case 13:
				{
					rootChildren.Values.Add( CreateClassNode( "BreakPieceExternal",
						("marker", new Kv3StringValue( "v13" )),
						("is_debris", new Kv3BooleanValue( true )),
						("health", new Kv3IntValue( 5 )),
						("burst_scale", new Kv3DoubleValue( 1.5 )),
						("burst_randomize", new Kv3DoubleValue( 2.5 )) ) );
					break;
				}
			case 14:
				{
					rootChildren.Values.Add( CreateClassNode( "BreakPieceEmbedded",
						("marker", new Kv3StringValue( "v14" )),
						("surface_prop", new Kv3StringValue( "metal" )),
						("collision_prop", new Kv3StringValue( "default" )) ) );
					break;
				}
			case 15:
				{
					rootChildren.Values.Add( CreateClassNode( "BreakCommand",
						("marker", new Kv3StringValue( "v15_break" )),
						("game_class", new Kv3StringValue( "break_create_joint_revolute" )),
						("game_keys", Obj(
							("enable_limit", new Kv3StringValue( "1" )),
							("anchor_position", new Kv3StringValue( "1 2 3" )) )) ) );
					rootChildren.Values.Add( CreateClassNode( "GenericGameData",
						("marker", new Kv3StringValue( "v15_gamedata" )),
						("game_class", new Kv3StringValue( "prop_data" )),
						("game_keys", Obj( ("breakable_count", new Kv3StringValue( "7" )) )) ) );
					rootChildren.Values.Add( CreateClassNode( "AnimEvent",
						("marker", new Kv3StringValue( "v15_event" )),
						("event_class", new Kv3StringValue( "AE_CL_CREATE_PARTICLE_EFFECT" )),
						("event_keys", Obj( ("name", new Kv3StringValue( "particles/test.vpcf" )) )) ) );
					break;
				}
			case 16:
				{
					rootChildren.Values.Add( CreateClassNode( "BodyGroup",
						("marker", new Kv3StringValue( "v16" )),
						("meshes", Arr( new Kv3StringValue( "meshA" ), new Kv3StringValue( "" ) )) ) );
					break;
				}
			case 17:
				{
					rootChildren.Values.Add( CreateClassNode( "BentNormalData", ("marker", new Kv3StringValue( "v17" )) ) );
					break;
				}
			case 18:
				{
					rootChildren.Values.Add( CreateClassNode( "GenericGameData",
						("marker", new Kv3StringValue( "v18" )),
						("game_class", new Kv3StringValue( "prop_data" )),
						("game_keys", Obj(
							("breakable_model", new Kv3StringValue( "model.vmdl" )),
							("breakable_skin", new Kv3StringValue( "2" )),
							("breakable_count", new Kv3IntValue( 10 )) )) ) );
					break;
				}
			case 19:
				{
					var propData = CreateClassNode( "GenericGameData",
						("marker", new Kv3StringValue( "v19_prop_data" )),
						("game_class", new Kv3StringValue( "prop_data" )),
						("game_keys", Obj(
							("carry_type", new Kv3StringValue( "2" )),
							("explosion_type", new Kv3StringValue( "big" )),
							("explosive_damage", new Kv3DoubleValue( 10 )),
							("explosive_radius", new Kv3DoubleValue( 20 )),
							("explosion_delay", new Kv3DoubleValue( 1 )),
							("explosion_buildup", new Kv3StringValue( "build" )),
							("blockLOS", new Kv3BooleanValue( true )),
							("AIWalkable", new Kv3BooleanValue( false )),
							("glow", new Kv3BooleanValue( true )),
							("physicsmode", new Kv3StringValue( "legacy" )),
							("multiplayer_break", new Kv3StringValue( "1" )) )) );
					rootChildren.Values.Add( CreateClassNode( "ContainerV20",
						("marker", new Kv3StringValue( "v19_parent" )),
						("children", Arr( propData )) ) );
					break;
				}
			case 20:
				{
					rootChildren.Values.Add( CreateClassNode( "BreakPieceEmbedded",
						("marker", new Kv3StringValue( "v20" )),
						("placement_bone", new Kv3StringValue( "spine" )) ) );
					break;
				}
			case 21:
				{
					rootChildren.Values.Add( CreateClassNode( "IKChain", ("marker", new Kv3StringValue( "v21" )) ) );
					break;
				}
			case 22:
				{
					rootChildren.Values.Add( CreateClassNode( "IKRigSimple", ("marker", new Kv3StringValue( "v22" )) ) );
					break;
				}
			case 23:
				{
					rootChildren.Values.Add( CreateClassNode( "NoOpNode",
						("marker", new Kv3StringValue( "v23" )),
						("value", new Kv3IntValue( 17 )) ) );
					break;
				}
			case 24:
				{
					rootChildren.Values.Add( CreateClassNode( "WeightList", ("marker", new Kv3StringValue( "v24" )) ) );
					break;
				}
			case 25:
				{
					rootChildren.Values.Add( CreateClassNode( "RenderMeshFile",
						("marker", new Kv3StringValue( "v25" )),
						("children", Arr(
							CreateClassNode( "OtherChild", ("name", new Kv3StringValue( "keep" )) ),
							CreateClassNode( "RemoveBoneAndChildren", ("bone_name", new Kv3StringValue( "BoneA" )) ),
							CreateClassNode( "RemoveBoneAndChildren", ("bone_name", new Kv3StringValue( "BoneB" )) ) )) ) );
					break;
				}
			case 26:
				{
					var preset = CreateClassNode( "PreviewPreset",
						("name", new Kv3StringValue( "preview_a" )),
						("children", Arr(
							CreateClassNode( "PreviewBoneMergedModel",
								("name", new Kv3StringValue( "merge" )),
								("model_name", new Kv3StringValue( "models/merge.vmdl" )) ),
							CreateClassNode( "PreviewAttachmentModel",
								("name", new Kv3StringValue( "attach" )),
								("model_name", new Kv3StringValue( "models/attach.vmdl" )),
								("attach_point", new Kv3StringValue( "hand" )),
								("use_additional_offset", new Kv3BooleanValue( true )),
								("relative_origin", Float3( 1, 2, 3 )),
								("relative_angles", Float3( 4, 5, 6 )) ),
							CreateClassNode( "UnknownPreviewChild",
								("marker", new Kv3StringValue( "copy_me" )) ) )) );
					rootChildren.Values.Add( CreateClassNode( "PreviewPresetList", ("children", Arr( preset )) ) );
					break;
				}
			case 27:
				{
					rootChildren.Values.Add( CreateClassNode( "AnimEvent",
						("marker", new Kv3StringValue( "v27" )),
						("event_class", new Kv3StringValue( "AE_NPC_START_POWERED_RAGDOLL" )),
						("event_keys", Obj( ("pose_control", new Kv3BooleanValue( true )) )) ) );
					break;
				}
			case 28:
				{
					rootChildren.Values.Add( CreateClassNode( "ClothEffectAnimEvent",
						("marker", new Kv3StringValue( "v28" )),
						("persistent", new Kv3BooleanValue( true )) ) );
					break;
				}
			case 29:
				{
					rootChildren.Values.Add( CreateClassNode( "JiggleBoneList" ) );
					rootChildren.Values.Add( CreateClassNode( "Softbody" ) );
					rootChildren.Values.Add( CreateClassNode( "ClothShapeList" ) );
					rootChildren.Values.Add( CreateClassNode( "KeepAfterCleanup", ("marker", new Kv3StringValue( "v29" )) ) );
					break;
				}
		}
	}

	private static void AssertTransitionResult( int fromVersion, Kv3Document document )
	{
		switch ( fromVersion )
		{
			case 0:
				{
					Assert.IsNull( FindRootChildByClass( document, "CommandProcedure" ) );
					var list = FindRootChildByClass( document, "CommandProcedureList" );
					Assert.IsNotNull( list );
					var children = GetArrayMember( list, "children" );
					Assert.AreEqual( 1, children.Values.Count );
					Assert.AreEqual( "CommandProcedure", GetClassName( (Kv3ObjectValue)children.Values[0] ) );
					break;
				}
			case 1:
				{
					var node = FindNodeByMarker( document.Root, "v1" );
					Assert.AreEqual( "default", GetStringValue( node, "surface_prop" ) );
					Assert.AreEqual( "default", GetStringValue( node, "collision_prop" ) );
					break;
				}
			case 2:
				{
					var node = FindNodeByMarker( document.Root, "v2" );
					Assert.AreEqual( "AnimFile", GetClassName( node ) );
					Assert.AreEqual( "looping", GetStringValue( node, "loop" ) );
					break;
				}
			case 3:
				{
					var node = FindNodeByMarker( document.Root, "v3" );
					Assert.AreEqual( "PhysicsFile", GetClassName( node ) );
					break;
				}
			case 4:
				{
					Assert.IsNull( FindRootChildByClass( document, "SequenceMarkupList" ) );
					var animationList = FindRootChildByClass( document, "AnimationList" );
					Assert.IsNotNull( animationList );
					var children = GetArrayMember( animationList, "children" );
					Assert.AreEqual( 2, children.Values.Count );
					var moved = FindNodeByMarker( animationList, "v4" );
					Assert.AreEqual( "AnimProxy", GetClassName( moved ) );
					break;
				}
			case 5:
				{
					var file = FindNodeByMarker( document.Root, "v5_file" );
					var anim = FindNodeByMarker( document.Root, "v5_anim" );
					var proxy = FindNodeByMarker( document.Root, "v5_proxy" );
					Assert.AreEqual( "idle", GetStringValue( file, "anim_name" ) );
					Assert.AreEqual( "run", GetStringValue( anim, "anim_name" ) );
					Assert.AreEqual( "proxy", GetStringValue( proxy, "anim_name" ) );
					Assert.IsFalse( HasMember( file, "sequence_name" ) );
					Assert.IsFalse( HasMember( anim, "sequence_name" ) );
					Assert.IsFalse( HasMember( proxy, "sequence_name" ) );
					break;
				}
			case 6:
				{
					Assert.IsNull( FindRootChildByClass( document, "BlendList" ) );
					var animationList = FindRootChildByClass( document, "AnimationList" );
					Assert.IsNotNull( animationList );
					Assert.IsNotNull( FindNodeByMarker( animationList, "v6" ) );
					break;
				}
			case 7:
				{
					var node = FindNodeByMarker( document.Root, "v7" );
					Assert.AreEqual( "idle", GetStringValue( node, "name" ) );
					Assert.IsFalse( HasMember( node, "anim_name" ) );
					break;
				}
			case 8:
				{
					var delta = FindNodeByMarker( document.Root, "v8_delta" );
					Assert.AreEqual( "AnimFile", GetClassName( delta ) );
					Assert.IsTrue( GetBoolValue( delta, "delta" ) );
					Assert.AreEqual( "a.anim", GetStringValue( delta, "source_filename" ) );
					Assert.IsFalse( HasMember( delta, "anim_name_a" ) );
					Assert.IsFalse( HasMember( delta, "anim_name_b" ) );
					Assert.IsFalse( HasMember( delta, "composite" ) );

					var children = GetArrayMember( delta, "children" );
					var subtract = (Kv3ObjectValue)children.Values[0];
					Assert.AreEqual( "Subtract", GetClassName( subtract ) );
					Assert.AreEqual( "B", GetStringValue( subtract, "anim_name" ) );
					Assert.AreEqual( 0L, GetIntValue( subtract, "frame" ) );
					break;
				}
			case 9:
				{
					var node = FindNodeByMarker( document.Root, "v9" );
					Assert.IsTrue( GetBoolValue( node, "recenter_on_parent_bone" ) );
					break;
				}
			case 10:
				{
					var node = FindNodeByMarker( document.Root, "v10" );
					Assert.AreEqual( "AnimAlign", GetClassName( node ) );
					break;
				}
			case 11:
				{
					var node = FindNodeByMarker( document.Root, "v11" );
					Assert.AreEqual( "PhysicsMeshFile", GetClassName( node ) );
					Assert.IsFalse( HasMember( node, "shapeType" ) );
					Assert.IsFalse( HasMember( node, "maxVerticesPerHull" ) );
					Assert.IsFalse( HasMember( node, "faceMergeAngle" ) );
					break;
				}
			case 12:
				{
					var capsule = FindNodeByMarker( document.Root, "v12_capsule" );
					Assert.IsFalse( HasMember( capsule, "cloth_collide" ) );
					Assert.IsFalse( HasMember( capsule, "cloth_collision_layer0" ) );
					var markup = FindNodeByMarker( document.Root, "v12_markup" );
					Assert.IsFalse( HasMember( markup, "body_type" ) );

					var clothList = FindRootChildByClass( document, "ClothShapeList" );
					Assert.IsNotNull( clothList );
					var clothChildren = GetArrayMember( clothList, "children" );
					Assert.AreEqual( 1, clothChildren.Values.Count );
					var clothShape = (Kv3ObjectValue)clothChildren.Values[0];
					Assert.AreEqual( "ClothShapeCapsule", GetClassName( clothShape ) );
					Assert.AreEqual( "capsule", GetStringValue( clothShape, "name" ) );
					break;
				}
			case 13:
				{
					var piece = FindNodeByMarker( document.Root, "v13" );
					Assert.AreEqual( "debris", GetStringValue( piece, "collision_group" ) );
					var children = GetArrayMember( piece, "children" );
					Assert.AreEqual( 2, children.Values.Count );
					var health = (Kv3ObjectValue)children.Values[0];
					var burst = (Kv3ObjectValue)children.Values[1];
					Assert.AreEqual( "health_override", GetStringValue( health, "game_class" ) );
					Assert.AreEqual( "uniform_burst", GetStringValue( burst, "game_class" ) );
					Assert.AreEqual( 5L, GetIntValue( GetObjectMember( health, "game_keys" ), "health" ) );
					break;
				}
			case 14:
				{
					var piece = FindNodeByMarker( document.Root, "v14" );
					var physicsChild = FindNodeByClass( piece, "PhysicsHullFromRender" );
					Assert.IsNotNull( physicsChild );
					Assert.AreEqual( "metal", GetStringValue( physicsChild, "surface_prop" ) );
					Assert.AreEqual( "default", GetStringValue( physicsChild, "collision_prop" ) );
					break;
				}
			case 15:
				{
					var breakCommand = FindNodeByMarker( document.Root, "v15_break" );
					var breakGameKeys = GetObjectMember( breakCommand, "game_keys" );
					Assert.IsInstanceOfType( GetMember( breakGameKeys, "enable_limit" ).Value, typeof( Kv3BooleanValue ) );
					Assert.IsInstanceOfType( GetMember( breakGameKeys, "anchor_position" ).Value, typeof( Kv3ArrayValue ) );

					var gameData = FindNodeByMarker( document.Root, "v15_gamedata" );
					var dataKeys = GetObjectMember( gameData, "game_keys" );
					Assert.IsInstanceOfType( GetMember( dataKeys, "breakable_count" ).Value, typeof( Kv3IntValue ) );

					var animEvent = FindNodeByMarker( document.Root, "v15_event" );
					var eventKeys = GetObjectMember( animEvent, "event_keys" );
					var resource = GetMember( eventKeys, "name" ).Value as Kv3TypedValue;
					Assert.IsNotNull( resource );
					Assert.AreEqual( "resource", resource.TypeName );
					break;
				}
			case 16:
				{
					var bodyGroup = FindNodeByMarker( document.Root, "v16" );
					Assert.IsFalse( HasMember( bodyGroup, "meshes" ) );
					var choices = GetArrayMember( bodyGroup, "children" );
					Assert.AreEqual( 2, choices.Values.Count );
					var firstChoiceMeshes = GetArrayMember( (Kv3ObjectValue)choices.Values[0], "meshes" );
					var secondChoiceMeshes = GetArrayMember( (Kv3ObjectValue)choices.Values[1], "meshes" );
					Assert.AreEqual( "meshA", ((Kv3StringValue)firstChoiceMeshes.Values[0]).Value );
					Assert.AreEqual( 0, secondChoiceMeshes.Values.Count );
					break;
				}
			case 17:
				{
					Assert.IsNull( FindNodeByClass( document.Root, "BentNormalData" ) );
					break;
				}
			case 18:
				{
					var gameData = FindNodeByMarker( document.Root, "v18" );
					var gameKeys = GetObjectMember( gameData, "game_keys" );
					Assert.IsFalse( HasMember( gameKeys, "breakable_model" ) );
					Assert.IsFalse( HasMember( gameKeys, "breakable_skin" ) );
					Assert.IsFalse( HasMember( gameKeys, "breakable_count" ) );
					break;
				}
			case 19:
				{
					var parent = FindNodeByMarker( document.Root, "v19_parent" );
					var children = GetArrayMember( parent, "children" );
					Assert.IsNotNull( FindChildByGameClass( children, "vr_carry_type" ) );
					Assert.IsNotNull( FindChildByGameClass( children, "explosion_behavior" ) );

					var propData = FindNodeByMarker( document.Root, "v19_prop_data" );
					var gameKeys = GetObjectMember( propData, "game_keys" );
					Assert.IsFalse( HasMember( gameKeys, "blockLOS" ) );
					Assert.IsFalse( HasMember( gameKeys, "carry_type" ) );
					Assert.IsFalse( HasMember( gameKeys, "explosion_type" ) );
					break;
				}
			case 20:
				{
					var node = FindNodeByMarker( document.Root, "v20" );
					Assert.AreEqual( "bone", GetStringValue( node, "placement_mode" ) );
					break;
				}
			case 21:
				{
					var node = FindNodeByMarker( document.Root, "v21" );
					Assert.AreEqual( "IKChainOld", GetClassName( node ) );
					break;
				}
			case 22:
				{
					Assert.IsNull( FindRootChildByMarker( document, "v22" ) );
					var ikData = FindRootChildByClass( document, "IKData" );
					Assert.IsNotNull( ikData );
					Assert.IsNotNull( FindNodeByMarker( ikData, "v22" ) );
					break;
				}
			case 23:
				{
					var node = FindNodeByMarker( document.Root, "v23" );
					Assert.AreEqual( 17L, GetIntValue( node, "value" ) );
					break;
				}
			case 24:
				{
					var node = FindNodeByMarker( document.Root, "v24" );
					Assert.AreEqual( 1.0, GetDoubleValue( node, "master_morph_weight" ), 0.0001 );
					break;
				}
			case 25:
				{
					var node = FindNodeByMarker( document.Root, "v25" );
					var children = GetArrayMember( node, "children" );
					var removeNodes = children.Values
						.OfType<Kv3ObjectValue>()
						.Where( x => GetClassName( x ) == "RemoveBoneAndChildren" )
						.ToArray();
					Assert.AreEqual( 1, removeNodes.Length );

					var boneNames = GetArrayMember( removeNodes[0], "bone_names" );
					CollectionAssert.AreEqual( new[] { "BoneA", "BoneB" }, boneNames.Values.Cast<Kv3StringValue>().Select( x => x.Value ).ToArray() );
					break;
				}
			case 26:
				{
					Assert.IsNull( FindNodeByClass( document.Root, "PreviewPresetList" ) );
					var dynamicConfigList = FindRootChildByClass( document, "DynamicConfigList" );
					Assert.IsNotNull( dynamicConfigList );
					var listChildren = GetArrayMember( dynamicConfigList, "children" );
					var config = (Kv3ObjectValue)listChildren.Values[0];
					Assert.AreEqual( "EditorDynamicConfig", GetClassName( config ) );
					Assert.AreEqual( "preview_a", GetStringValue( config, "name" ) );

					var configChildren = GetArrayMember( config, "children" );
					Assert.AreEqual( "bonemerge", GetStringValue( (Kv3ObjectValue)configChildren.Values[0], "attachment_type" ) );
					Assert.AreEqual( "attach", GetStringValue( (Kv3ObjectValue)configChildren.Values[1], "attachment_type" ) );
					Assert.AreEqual( "hand", GetStringValue( (Kv3ObjectValue)configChildren.Values[1], "attach_point" ) );
					Assert.AreEqual( "UnknownPreviewChild", GetClassName( (Kv3ObjectValue)configChildren.Values[2] ) );
					break;
				}
			case 27:
				{
					var node = FindNodeByMarker( document.Root, "v27" );
					var eventKeys = GetObjectMember( node, "event_keys" );
					Assert.IsFalse( HasMember( eventKeys, "pose_control" ) );
					Assert.AreEqual( "AbsolutePoseControl", GetStringValue( eventKeys, "pose_control_type" ) );
					break;
				}
			case 28:
				{
					var node = FindNodeByMarker( document.Root, "v28" );
					Assert.AreEqual( 1L, GetIntValue( node, "operation" ) );
					Assert.IsTrue( GetBoolValue( node, "persistent" ) );
					break;
				}
			case 29:
				{
					Assert.IsNull( FindNodeByClass( document.Root, "JiggleBoneList" ) );
					Assert.IsNull( FindNodeByClass( document.Root, "Softbody" ) );
					Assert.IsNull( FindNodeByClass( document.Root, "ClothShapeList" ) );
					Assert.IsNotNull( FindRootChildByClass( document, "KeepAfterCleanup" ) );
					break;
				}
		}
	}

	private static Kv3Document CreateBaseDocument( int version )
	{
		var rootNode = CreateClassNode( "RootNode", ("children", new Kv3ArrayValue()) );
		var root = Obj( ("rootNode", rootNode) );
		var format = ModelDocFormats.GetByVersion( version );
		return new Kv3Document(
			new Kv3Header( "text", EncodingGuid, format.Name, format.Guid.ToString( "D" ) ),
			root );
	}

	private static Kv3Document CloneDocument( Kv3Document document )
	{
		var clone = CloneValue( document.Root );
		return new Kv3Document(
			new Kv3Header( document.Header.EncodingName, document.Header.EncodingVersion, document.Header.FormatName, document.Header.FormatVersion ),
			clone );
	}

	private static Kv3Value CloneValue( Kv3Value value )
	{
		switch ( value )
		{
			case Kv3NullValue:
				return Kv3NullValue.Instance;
			case Kv3BooleanValue boolValue:
				return new Kv3BooleanValue( boolValue.Value );
			case Kv3IntValue intValue:
				return new Kv3IntValue( intValue.Value );
			case Kv3UIntValue uintValue:
				return new Kv3UIntValue( uintValue.Value );
			case Kv3DoubleValue doubleValue:
				return new Kv3DoubleValue( doubleValue.Value );
			case Kv3StringValue stringValue:
				return new Kv3StringValue( stringValue.Value );
			case Kv3ArrayValue arrayValue:
				{
					var clone = new Kv3ArrayValue();
					foreach ( var element in arrayValue.Values )
					{
						clone.Values.Add( CloneValue( element ) );
					}

					return clone;
				}
			case Kv3ObjectValue objectValue:
				{
					var clone = new Kv3ObjectValue();
					foreach ( var member in objectValue.Members )
					{
						clone.Members.Add( new Kv3Member( member.Name, CloneValue( member.Value ) ) );
					}

					return clone;
				}
			case Kv3TypedValue typedValue:
				return new Kv3TypedValue( typedValue.TypeName, typedValue.Flags, CloneValue( typedValue.Value ) );
			default:
				throw new InvalidOperationException( $"Unhandled value type {value.GetType().Name}." );
		}
	}

	private static Kv3ArrayValue GetRootChildren( Kv3Document document ) => GetArrayMember( GetObjectMember( (Kv3ObjectValue)document.Root, "rootNode" ), "children" );

	private static Kv3ObjectValue FindRootChildByClass( Kv3Document document, string className )
	{
		foreach ( var value in GetRootChildren( document ).Values )
		{
			if ( value is not Kv3ObjectValue node )
				continue;

			if ( string.Equals( GetClassName( node ), className, StringComparison.Ordinal ) )
				return node;
		}

		return null;
	}

	private static Kv3ObjectValue FindRootChildByMarker( Kv3Document document, string marker )
	{
		foreach ( var value in GetRootChildren( document ).Values )
		{
			if ( value is not Kv3ObjectValue node )
				continue;

			if ( string.Equals( GetStringValue( node, "marker", string.Empty ), marker, StringComparison.Ordinal ) )
				return node;
		}

		return null;
	}

	private static Kv3ObjectValue FindNodeByClass( Kv3Value root, string className )
	{
		return EnumerateObjects( root ).FirstOrDefault( x => string.Equals( GetClassName( x ), className, StringComparison.Ordinal ) );
	}

	private static Kv3ObjectValue FindNodeByMarker( Kv3Value root, string marker )
	{
		var node = EnumerateObjects( root )
			.FirstOrDefault( x => string.Equals( GetStringValue( x, "marker", string.Empty ), marker, StringComparison.Ordinal ) );
		Assert.IsNotNull( node, $"Could not find node with marker '{marker}'." );
		return node;
	}

	private static IEnumerable<Kv3ObjectValue> EnumerateObjects( Kv3Value value )
	{
		if ( value is Kv3ObjectValue obj )
		{
			yield return obj;
			foreach ( var member in obj.Members )
			{
				foreach ( var child in EnumerateObjects( member.Value ) )
				{
					yield return child;
				}
			}

			yield break;
		}

		if ( value is Kv3ArrayValue array )
		{
			foreach ( var childValue in array.Values )
			{
				foreach ( var child in EnumerateObjects( childValue ) )
				{
					yield return child;
				}
			}

			yield break;
		}

		if ( value is Kv3TypedValue typed )
		{
			foreach ( var child in EnumerateObjects( typed.Value ) )
			{
				yield return child;
			}
		}
	}

	private static string GetClassName( Kv3ObjectValue node ) => GetStringValue( node, "_class", string.Empty );

	private static Kv3ObjectValue FindChildByGameClass( Kv3ArrayValue children, string gameClass )
	{
		foreach ( var value in children.Values )
		{
			if ( value is not Kv3ObjectValue node )
				continue;

			if ( !string.Equals( GetClassName( node ), "GenericGameData", StringComparison.Ordinal ) )
				continue;

			if ( string.Equals( GetStringValue( node, "game_class" ), gameClass, StringComparison.Ordinal ) )
				return node;
		}

		return null;
	}

	private static bool HasMember( Kv3ObjectValue node, string memberName ) => node.Members.Any( x => string.Equals( x.Name, memberName, StringComparison.Ordinal ) );

	private static Kv3Member GetMember( Kv3ObjectValue node, string memberName )
	{
		var member = node.Members.FirstOrDefault( x => string.Equals( x.Name, memberName, StringComparison.Ordinal ) );
		Assert.IsNotNull( member, $"Missing member '{memberName}'." );
		return member;
	}

	private static string GetStringValue( Kv3ObjectValue node, string memberName, string defaultValue = "" )
	{
		var member = node.Members.FirstOrDefault( x => string.Equals( x.Name, memberName, StringComparison.Ordinal ) );
		if ( member is null )
			return defaultValue;

		return member.Value switch
		{
			Kv3StringValue stringValue => stringValue.Value,
			Kv3BooleanValue boolValue => boolValue.Value ? "1" : "0",
			Kv3IntValue intValue => intValue.Value.ToString( CultureInfo.InvariantCulture ),
			Kv3UIntValue uintValue => uintValue.Value.ToString( CultureInfo.InvariantCulture ),
			Kv3DoubleValue doubleValue => doubleValue.Value.ToString( "R", CultureInfo.InvariantCulture ),
			Kv3TypedValue typedValue when typedValue.Value is Kv3StringValue innerString => innerString.Value,
			_ => defaultValue
		};
	}

	private static bool GetBoolValue( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		return member.Value switch
		{
			Kv3BooleanValue boolValue => boolValue.Value,
			Kv3IntValue intValue => intValue.Value != 0,
			_ => false
		};
	}

	private static long GetIntValue( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		return member.Value switch
		{
			Kv3IntValue intValue => intValue.Value,
			Kv3UIntValue uintValue => (long)uintValue.Value,
			Kv3DoubleValue doubleValue => (long)doubleValue.Value,
			_ => 0
		};
	}

	private static double GetDoubleValue( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		return member.Value switch
		{
			Kv3DoubleValue doubleValue => doubleValue.Value,
			Kv3IntValue intValue => intValue.Value,
			_ => 0
		};
	}

	private static double[] GetFloatArray( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		Assert.IsInstanceOfType( member.Value, typeof( Kv3ArrayValue ) );

		var array = (Kv3ArrayValue)member.Value;
		var values = new double[array.Values.Count];
		for ( var i = 0; i < array.Values.Count; i++ )
		{
			Assert.IsInstanceOfType( array.Values[i], typeof( Kv3DoubleValue ) );
			values[i] = ((Kv3DoubleValue)array.Values[i]).Value;
		}

		return values;
	}

	private static Kv3ObjectValue GetObjectMember( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		Assert.IsInstanceOfType( member.Value, typeof( Kv3ObjectValue ) );
		return (Kv3ObjectValue)member.Value;
	}

	private static Kv3ArrayValue GetArrayMember( Kv3ObjectValue node, string memberName )
	{
		var member = GetMember( node, memberName );
		Assert.IsInstanceOfType( member.Value, typeof( Kv3ArrayValue ) );
		return (Kv3ArrayValue)member.Value;
	}

	private static Kv3ObjectValue CreateClassNode( string className, params (string Name, Kv3Value Value)[] members )
	{
		var node = new Kv3ObjectValue();
		node.Members.Add( new Kv3Member( "_class", new Kv3StringValue( className ) ) );
		foreach ( var member in members )
		{
			node.Members.Add( new Kv3Member( member.Name, member.Value ) );
		}

		return node;
	}

	private static Kv3ObjectValue Obj( params (string Name, Kv3Value Value)[] members )
	{
		var obj = new Kv3ObjectValue();
		foreach ( var member in members )
		{
			obj.Members.Add( new Kv3Member( member.Name, member.Value ) );
		}

		return obj;
	}

	private static Kv3ArrayValue Arr( params Kv3Value[] values )
	{
		return new Kv3ArrayValue( values );
	}

	private static Kv3ArrayValue Float3( double x, double y, double z )
	{
		return new Kv3ArrayValue( [new Kv3DoubleValue( x ), new Kv3DoubleValue( y ), new Kv3DoubleValue( z )] );
	}
}
