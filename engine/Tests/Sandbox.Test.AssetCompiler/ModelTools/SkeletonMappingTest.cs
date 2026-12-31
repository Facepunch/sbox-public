using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelTools;

namespace TestAssetCompiler;

[TestClass]
public class SkeletonMappingTest
{
	const string Types = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
		{
			skeleton_list =
			[
				{
					id = "biped"
					chains =
					[
						{ id = "root" elements = [ { id = "Hips" aliases = [ "hip", "pelvis" ] } ] },
						{ id = "arm" parent_chain = "spine" chain_side = "left" elements = [ { id = "LeftArm" aliases = [ "upperarm", "arm" ] }, { id = "LeftHand" aliases = [ "hand" ] } ] },
						{ id = "spine" parent_chain = "root" elements = [ { id = "Spine" aliases = [ "spine_0" ] }, { id = "Spine1" aliases = [ "spine_1" ] } ] },
						{ id = "leg" parent_chain = "root" chain_side = "right" elements = [ { id = "RightLeg" aliases = [ "leg_upper" ] } ] },
						{ id = "loop" parent_chain = "loop" elements = [ { id = "Loop" } ] },
					]
				},
			]
		}
		""";

	static List<MappedBone> Map( params string[] bones ) => SkeletonMapping.Map( Kv3TextSerializer.Parse( Types ).Root, "Biped", bones );

	[TestMethod]
	public void EveryPartIsAfterTheOneItIsOn()
	{
		var mapped = Map( "pelvis", "spine_0", "hand_R", "hand_L", "arm_L", "leg_upper_L", "leg_upper_R" );
		CollectionAssert.AreEqual( new MappedBone[]
		{
			new( "root", "Hips", "pelvis", "" ),
			new( "leg", "RightLeg", "leg_upper_R", "Hips" ),
			new( "spine", "Spine", "spine_0", "Hips" ),
			new( "spine", "Spine1", "", "Spine" ),
			new( "arm", "LeftArm", "arm_L", "Spine1" ),
			new( "arm", "LeftHand", "hand_L", "LeftArm" ),
		}, mapped );
	}

	[TestMethod]
	public void ABoneWithTheNameOfAPartIsIt() => Assert.AreEqual( "hips", Map( "pelvis", "hips" )[0].Bone );

	[TestMethod]
	public void EarlierAliasesComeFirst() => Assert.AreEqual( "l_upperarm", Map( "arm_l", "l_upperarm" ).Single( x => x.Element == "LeftArm" ).Bone );

	[TestMethod]
	public void SkeletonsOfNoKnownKindHaveNoParts() =>
		Assert.AreEqual( 0, SkeletonMapping.Map( Kv3TextSerializer.Parse( Types ).Root, "quadruped", ["pelvis"] ).Count );
}
