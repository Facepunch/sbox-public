using Sandbox;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>What makes bones of a model follow others.</summary>
[TestClass]
public class ModelConstraintsTest
{
	static string Input( string bone, string members = "" ) => Node( "AnimConstraintBoneInput", $"parent_bone = \"{bone}\"\n{members}" );

	static string Output( string bone, string members = "" ) => Node( "AnimConstraintSlave", $"parent_bone = \"{bone}\"\n{members}" );

	static Result Constrain( params string[] constraints ) => Compile( [Bones, Node( "AnimConstraintList", "", constraints )] );

	static string One( string kind, string members, params string[] children )
	{
		var made = Constrain( Node( kind, members, children ) );
		Assert.AreEqual( 0, made.Errors.Count + made.Warnings.Count );
		return Show( made.Keys.GetArray( "BoneConstraintList" ).Single() );
	}

	static uint Hash( string name ) => new StringToken( name ).Value;

	static string Slave( string bone, string rest = "m_flWeight=1 m_vBasePosition=[0 0 0] m_qBaseOrientation=[0 0 0 1]" ) => $"m_slaves=[{{m_nBoneHash={Hash( bone )} {rest} m_sName=''}}]";

	static string Target( string bone, string rest = "m_flWeight=1 m_vOffset=[0 0 0] m_qOffset=[0 0 0 1]", string attachment = "false" ) => $"m_targets=[{{m_nBoneHash={Hash( bone )} {rest} m_bIsAttachment={attachment} m_sName=''}}]";

	[TestMethod]
	public void EachSaysWhatItMovesAndWhatItFollows()
	{
		Assert.AreEqual( $"{{_class='CTiltTwistConstraint' m_name='' m_vUpVector=[0 0 0] {Slave( "hand", "m_flWeight=0.5 m_vBasePosition=[1 2 3] m_qBaseOrientation=[0 0 1 0]" )} {Target( "arm", "m_flWeight=0.25 m_vOffset=[0 0 4] m_qOffset=[0 0 0.707 0.707]" )} m_nTargetAxis=1 m_nSlaveAxis=2}}",
			One( "AnimConstraintTiltTwist", "input_axis = 1\nslave_axis = 2", Input( "arm", "weight = 0.25\nrelative_origin = [ 0, 0, 4 ]\nrelative_angles = [ 0, 90, 0 ]" ), Output( "hand", "weight = 0.5\nrelative_origin = [ 1, 2, 3 ]\nrelative_angles = [ 0, 180, 0 ]" ) ) );
		Assert.AreEqual( $"{{_class='COrientConstraint' m_name='' m_vUpVector=[0 0 0] {Slave( "hand" )} {Target( "arm" )}}}", One( "AnimConstraintOrient", "", Input( "arm" ), Output( "hand" ) ) );
		Assert.AreEqual( $"{{_class='CPointConstraint' m_name='' m_vUpVector=[0 0 0] {Slave( "hand" )} {Target( "grip", attachment: "true" )}}}", One( "AnimConstraintPoint", "", Node( "AnimConstraintAttachmentInput", "parent_attachment = \"grip\"" ), Output( "hand" ) ) );
		Assert.AreEqual( $"{{_class='CAimConstraint' m_name='' m_vUpVector=[0 0 1] {Slave( "hand" )} {Target( "arm" )} m_qAimOffset=[0 0 0.707 0.707] m_nUpType=3}}", One( "AnimConstraintAim", "aim_offset = [ 0, 90, 0 ]\nup_type = 3", Input( "arm" ), Output( "hand" ) ) );
		Assert.AreEqual( $"{{_class='CTwistConstraint' m_name='' m_vUpVector=[0 1 0] {Slave( "hand" )} {Target( "arm" )} m_bInverse=true m_qParentBindRotation=[0 0 0 1] m_qChildBindRotation=[0 0 1 0]}}", One( "AnimConstraintTwist", "inverse = true\nup_vector = [ 0, 1, 0 ]\nchild_bind_rotation = [ 0, 180, 0 ]", Input( "arm" ), Output( "hand" ) ) );

		// There are six channels
		Assert.AreEqual( $"{{_class='CMorphConstraint' m_name='' m_vUpVector=[0 0 0] {Slave( "hand" )} {Target( "arm" )} m_sTargetMorph='smile' m_nSlaveChannel=5 m_flMin=0 m_flMax=2}}", One( "AnimConstraintMorph", "target_morph_control = \"smile\"\nslave_channel = 9\nmax_value = 2.0", Input( "arm" ), Output( "hand" ) ) );
	}

	[TestMethod]
	public void AParentConstraintTurnsAroundXYAndZ()
	{
		static string Turned( string angles ) => One( "AnimConstraintParent", $"constrained_bone = \"hand\"\nweight = 0.5\ntranslation_offset = [ 1, 2, 3 ]\nrotation_offset_xyz = [ {angles} ]", Input( "arm" ) );
		StringAssert.Contains( Turned( "90, 0, 0" ), Slave( "hand", "m_flWeight=0.5 m_vBasePosition=[1 2 3] m_qBaseOrientation=[0.707 0 0 0.707]" ) );
		StringAssert.Contains( Turned( "0, 90, 0" ), "m_qBaseOrientation=[0 0.707 0 0.707]" );
		StringAssert.Contains( Turned( "0, 0, 90" ), "m_qBaseOrientation=[0 0 0.707 0.707]" );
	}

	[TestMethod]
	public void PosesGoWithWhereSomethingIs()
	{
		Assert.AreEqual( "{_class='CBoneConstraintPoseSpaceMorph' m_sBoneName='arm' m_sAttachmentName='grip' m_outputMorph=['smile'] m_inputList=[{m_inputValue=[1 2 3] m_outputWeightList=[0.5]}] m_bClamp=true m_eRbfType=2 m_flFalloff=1}",
			One( "AnimConstraintPoseSpaceMorph", "m_sBoneName = \"arm\"\nm_sAttachmentName = \"grip\"\nm_outputMorph = [ \"smile\" ]\nm_inputList = [ { m_inputValue = [ 1, 2, 3 ] m_outputWeightList = [ 0.5 ] } ]\nm_bClamp = true\nm_eRbfType = 2" ) );

		// Position, size and rotation, which older ones have no size in
		Assert.AreEqual( $"{{_class='CBoneConstraintPoseSpaceBone' m_name='pose' m_vUpVector=[0 0 0] {Slave( "hand" ).Replace( "m_sName=''", "m_sName='hand'" )} {Target( "grip", attachment: "true" ).Replace( "m_sName=''", "m_sName='grip'" )} m_inputList=[{{m_inputValue=[0 0 1] m_outputTransformList=[[1 2 3 1 0 0 1 0] [0 0 0 1 0 0 0 1]]}}] m_eRbfType=0 m_flFalloff=3}}",
			One( "AnimConstraintPoseSpaceBone", $"m_name = \"pose\"\nm_flFalloff = 3.0\nm_slaves = [ {{ m_nBoneHash = {Hash( "hand" )} m_flWeight = 1.0 m_sName = \"hand\" }} ]\nm_targets = [ {{ m_nBoneHash = {Hash( "grip" )} m_flWeight = 1.0 m_bIsAttachment = true m_sName = \"grip\" }} ]\nm_inputList = [ {{ m_inputValue = [ 0, 0, 1 ] m_outputTransformList = [ [ 1, 2, 3, 0, 0, 1, 0 ], [ 1 ] ] }} ]" ) );
	}

	[TestMethod]
	public void OneThatMovesABoneIsBeforeThoseThatLookAtIt()
	{
		// The hand is on the arm, so it moves with it
		var made = Constrain( Node( "AnimConstraintOrient", "", Input( "hand" ), Output( "root" ) ), Node( "AnimConstraintPoint", "", Input( "root" ), Output( "arm" ) ) );
		CollectionAssert.AreEqual( new[] { "CPointConstraint", "COrientConstraint" }, made.Keys.GetArray( "BoneConstraintList" ).Select( x => x.GetString( "_class" ) ).ToArray() );
	}

	[TestMethod]
	public void OneThatLeavesSomethingOutDoesNothing()
	{
		var made = Constrain( Node( "AnimConstraintOrient", "", Input( "" ), Output( "hand" ) ), Node( "AnimConstraintPoint", "", Input( "arm" ), Output( "" ) ), Node( "AnimConstraintParent", "", Input( "arm" ) ) );
		Assert.AreEqual( "[null null null]", made["BoneConstraintList"] );
		Assert.AreEqual( 3, made.Warnings.Count );
		Assert.AreEqual( 0, made.Errors.Count );
	}
}
