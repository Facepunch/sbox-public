using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>Chains of joints that reach for things, and hands that motion controllers move.</summary>
[TestClass]
public class ModelIkTest
{
	static string Joint( string bone, params string[] children ) => Node( "IKChainJoint", $"bone = \"{bone}\"", children );

	static string Chain( string members, params string[] children ) => Node( "IKData", "", Node( "IKChain", $"name = \"reach\"\n{members}", children ) );

	const string Target = "\"m_DefaultTargetSettings.m_Bone\" = { m_Name = \"hand\" }";

	[TestMethod]
	public void AChainHasItsJointsAndLimits()
	{
		var made = Compile( [Bones, Chain( $"{Target}\n\"m_DefaultSolverSettings.m_SolverType \" = \"FABRIK\"\n\"m_Data.m_bParentJointRequiresAlignment\" = false",
			Joint( "root", Node( "IKJointConstraint_Hinge", "min_degrees = -180.0\nhinge_axis = \"Left\"" ), Joint( "arm", Node( "IKJointConstraint_Plane", "plane = [ 0, 2, 0, 5 ]" ), Joint( "hand" ) ) ) )] );
		Assert.AreEqual( 0, made.Errors.Count );

		const string Rest = "m_qFixupRotation=[0 0 0 1]}";
		Assert.AreEqual( "[{m_Name='reach' m_Joints=[" +
			$"{{m_Bone={{m_Name='root'}} m_JointConstraintData=[{{_class='CIKJointConstraintData_Hinge' m_flMinRadians=-3.142 m_flMaxRadians=1.571 m_HingeAxis='Left'}}] {Rest} " +
			$"{{m_Bone={{m_Name='arm'}} m_JointConstraintData=[{{_class='CIKJointConstraintData_Plane' m_Plane=[0 1 0 5]}}] {Rest} " +
			$"{{m_Bone={{m_Name='hand'}} m_JointConstraintData=[] {Rest}] m_EndEffectorFixedOffsetAttachment={{m_Name=''}} m_ParentJoint={{m_Bone={{m_Name=''}} m_JointConstraintData=[] {Rest} " +
			"m_bDoBonesOrientAlongPositiveX=true m_DefaultSolverSettings={m_SolverType='IKSOLVER_Fabrik'} " +
			"m_DefaultTargetSettings={m_TargetSource='Bone' m_Bone={m_Name='hand'} m_AnimgraphParameterNamePosition={m_id=4294967295} m_TargetCoordSystem='World Space'} m_bParentJointRequiresAlignment=false}]",
			Show( made.Keys.Get( "ikdata" ).Get( "m_IKChains" ) ) );
		StringAssert.StartsWith( Show( made.Keys.Get( "ikdata" ).Get( "m_ControlRigData" ) ), "{m_ChainData=[] m_TiltBone={m_Name=''} m_flInitialMasterBlendAmount=1" );
	}

	[TestMethod]
	public void AChainThatCannotReachIsAnError()
	{
		StringAssert.Contains( Compile( [Bones, Chain( Target, Joint( "arm" ) )] ).Errors.Single(), "needs at least 2 joints" );
		StringAssert.Contains( Compile( [Bones, Chain( Target, Joint( "arm", Joint( "nose" ) ) )] ).Errors.Single(), "\"nose\" isn't in the model" );
		StringAssert.Contains( Compile( [Bones, Chain( Target, Joint( "arm", Joint( "" ) ) )] ).Errors.Single(), "has no bone" );
		StringAssert.Contains( Compile( [Bones, Chain( "", Joint( "arm", Joint( "hand" ) ) )] ).Errors.Single(), "has no target bone" );

		// Something else than a bone says where it goes
		Assert.AreEqual( 0, Compile( [Bones, Chain( "\"m_DefaultTargetSettings.m_TargetSource\" = \"Animgraph Parameter\"", Joint( "arm", Joint( "hand" ) ) )] ).Errors.Count );
	}

	[TestMethod]
	public void ARigHasRulesForItsChains()
	{
		static string Rig( string members ) => Node( "IKData", "", Node( "IKRigBiped", $"tilt_bone = \"root\"\n{members}", Node( "IKChainOld",
			"name = \"leg\"\nend_effector_bone = \"hand\"\nroot_bone = \"arm\"\nsolver = \"IKSOLVER_DogLeg3Bone\"\nhyperextension_break_angle_threshold = 180.0",
			Node( "IKJointConstraint_Hinge", "constrained_joint = \"arm\"\nmin_radians = -1.0\nmax_radians = 1.0" ), Node( "IKRuleGround", "trace_height = 9.0" ), Node( "IKRuleFollowAnimation" ), Node( "IKRuleDebug" ) ) ) );
		var data = Compile( [Bones, Rig( "" )] ).Keys.Get( "ikdata" );
		var rig = data.Get( "m_ControlRigData" );
		Assert.AreEqual( "'IKSYSTEMTYPE_Animgraph'", Show( rig.Get( "m_SystemType" ) ) );
		Assert.AreEqual( "{m_Name='root'}", Show( rig.Get( "m_TiltBone" ) ) );

		var chain = rig.GetArray( "m_ChainData" ).Single();
		Assert.AreEqual( "'IKSOLVER_DogLeg3Bone'", Show( chain.Get( "m_SolverType" ) ) );
		Assert.AreEqual( "-1", Show( chain.Get( "m_flHyperExtensionLockReleaseDotThreshold" ) ) );
		Assert.AreEqual( "[{m_Bone={m_Name='arm'} m_pJointConstraintData={_class='CIKJointConstraintData_Hinge' m_flMinRadians=-1 m_flMaxRadians=1 m_HingeAxis='Up'}}]", Show( chain.Get( "m_JointConstraintPairs" ) ) );
		Assert.AreEqual( "[{_class='CIKRuleData_Ground_VirtualPlanes' m_flRaycastHeight=9 m_flRaycastRadius=-1 m_flZSpringStiffness=-1 m_flNormalSpringStiffness=-1 m_LockBoneInfluenceDriver={m_Name=''}} {_class='CIKRuleData_FollowAnimation'} {_class='CIKRuleData_Debug'}]", Show( chain.Get( "m_RuleData" ) ) );

		// It's there as a chain of the newer kind too, which reaches for its own end
		var made = data.GetArray( "m_IKChains" ).Single();
		Assert.AreEqual( "'leg'", Show( made.Get( "m_Name" ) ) );
		Assert.AreEqual( "{m_Name='hand'}", Show( made.Get( "m_DefaultTargetSettings" ).Get( "m_Bone" ) ) );

		// One for no system has nothing in it
		Assert.AreEqual( "[]", Show( Compile( [Bones, Rig( "system = \"None\"" )] ).Keys.Get( "ikdata" ).Get( "m_IKChains" ) ) );
	}

	static string Finger( string name, int number, string bone, string members = "" ) => Node( "Finger Chain", $"name = \"{name}\"\ntipparentbone = \"{bone}\"\ntipoffset = [ 3, 0, 0 ]\n{members}",
		Node( "Finger Source", $"index = {number}" ), Node( "Finger Bone", $"bone = \"{bone}\"" ) );

	static Result Hand( params string[] fingers ) => Compile( [
		Node( "Skeleton", "", Bone( "wrist", "0, 0, 0", "0, 90, 0" ), Bone( "thumb", "1, 0, 0", "0, 0, 0" ), Bone( "index", "4, -1, 0", "0, 0, 0" ), Bone( "pinky", "4, 1, 0", "0, 0, 0" ) ),
		Node( "GameDataList", "", Node( "SkeletalInputSettings", "name = \"left\"\nhandtype = 0", [Node( "Wrist Bone", "bone = \"wrist\"" ), .. fingers] ) )] );

	[TestMethod]
	public void AHandIsFittedToTheControllers()
	{
		var hand = Hand( Finger( "thumb", 0, "thumb" ), Finger( "pinky", 4, "pinky" ), Finger( "index", 1, "index" ) ).Keys.Get( "SkeletalInputSettings" );
		Assert.AreEqual( "'index'", Show( hand.Get( "m_outerKnuckle1" ) ) );
		Assert.AreEqual( "'pinky'", Show( hand.Get( "m_outerKnuckle2" ) ) );
		Assert.AreEqual( "'AnimVRHand_Left'", Show( hand.Get( "m_eHand" ) ) );

		// The wrist faces left, and the fingers are forward
		Assert.AreEqual( "[{m_name='wrist' m_vForwardLS=[0 -1 0] m_vUpLS=[0 0 1] m_vOffset=[0 0 0]}]", Show( hand.Get( "m_wristBones" ) ) );

		// A thumb is as long as its bones are, and the others by how far they reach from the middle of the knuckles
		var ratios = hand.GetArray( "m_fingers" ).ToDictionary( x => x.GetString( "m_name" ), x => x.GetFloat( "m_flFingerScaleRatio" ) );
		Assert.AreEqual( 3 / 4.07035f, ratios["thumb"], 0.0001f );
		Assert.AreEqual( MathF.Sqrt( 10 ) / 3.94154f, ratios["index"], 0.0001f );
		Assert.AreEqual( MathF.Sqrt( 10 ) / 3.05139f, ratios["pinky"], 0.0001f );
		StringAssert.Contains( Show( hand.GetArray( "m_fingers" )[2] ), "m_targets=[{m_nFingerIndex='AnimVrFinger_Index' m_flFingerWeight=1}] m_bones=[{m_boneName='index' m_hingeAxis=[0 0 1] m_vCapsulePos1=[0 0 0] m_vCapsulePos2=[1 0 0] m_flMinAngle=-180 m_flMaxAngle=180 m_flRadius=0.5}]" );
	}

	[TestMethod]
	public void AHandThatCannotBeFittedIsAnError()
	{
		StringAssert.Contains( Hand( Finger( "index", 1, "index" ) ).Errors.Single(), "at least two fingers" );
		StringAssert.Contains( Hand( Finger( "thumb", 0, "thumb" ), Finger( "index", 1, "index" ) ).Errors.Single(), "two fingers besides the thumb" );
		StringAssert.Contains( Hand( Finger( "index", 1, "index" ), Finger( "pinky", 9, "pinky" ) ).Errors.Single(), "isn't a finger" );
		StringAssert.Contains( Hand( Finger( "index", 1, "index" ), Finger( "pinky", 4, "pinky", "metacarpalbone = \"nose\"" ) ).Errors.Single(), "\"nose\" isn't in the model" );
	}
}
