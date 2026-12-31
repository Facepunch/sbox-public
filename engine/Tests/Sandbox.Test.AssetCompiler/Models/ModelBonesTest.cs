using Sandbox;
using Sandbox.AssetCompiler.Models;
using Sandbox.AssetCompiler.Physics;

namespace TestAssetCompiler;

[TestClass]
public class ModelBonesTest
{
	static ModelBones Make( params (string Name, string Parent)[] bones )
	{
		var made = new ModelBones();
		foreach ( var (name, parent) in bones ) made.Add( name, parent, new( new Vector3( 1, 2, 3 ), Rotation.FromYaw( 90 ) ) );
		return made;
	}

	static string Names( ModelBones bones ) => string.Join( " ", bones.All.Select( x => $"{x.Parent?.Name}>{x.Name}" ) );

	[TestMethod]
	public void OnesOnABoneThatGoesStayWhereTheyAre()
	{
		var bones = Make( ("a", null), ("b", "a"), ("c", "b"), ("d", "b"), ("e", "a") );
		var before = bones.Find( "d" ).World;
		bones.Remove( bones.Find( "b" ) );
		Assert.AreEqual( ">a a>c a>d a>e", Names( bones ) );
		Assert.IsTrue( before.AlmostEqual( bones.Find( "d" ).World, 0.0001f ) );
	}

	[TestMethod]
	public void TheFirstWithANameWins()
	{
		var bones = Make( ("a", null) );
		Assert.IsNull( bones.Add( "A", null, Transform.Zero ) );
		Assert.IsNull( bones.Add( "", null, Transform.Zero ) );
		Assert.AreEqual( 1, bones.Count );
	}

	[TestMethod]
	public void BonesCanTradeNames()
	{
		var bones = Make( ("root", null), ("hand_L", "root"), ("hand_R", "root"), ("foot_l", "root"), ("spine", "root"), ("toe_L_end", "root") );
		var swapped = bones.SwappedSides();
		Assert.AreEqual( "hand_R", swapped["hand_L"] );
		Assert.AreEqual( "hand_L", swapped["hand_R"] );
		Assert.AreEqual( "foot_r", swapped["foot_l"] );
		Assert.AreEqual( "toe_R_end", swapped["toe_L_end"] );
		Assert.IsFalse( swapped.ContainsKey( "spine" ) );

		var left = bones.Find( "hand_L" );
		bones.Rename( swapped );
		Assert.AreEqual( "hand_R", left.Name );
		Assert.AreSame( left, bones.Find( "hand_r" ) );
	}

	[TestMethod]
	public void MirroringKeepsBonesOnTheirParents()
	{
		var bones = Make( ("a", null), ("b", "a") );
		var before = bones.Find( "b" ).World.Position;
		bones.Resize( new( 2, false, true, false, false ) );
		var after = bones.Find( "b" ).World.Position;
		Assert.IsTrue( after.AlmostEqual( before * new Vector3( 2, -2, 2 ), 0.001f ), $"{after}" );
	}
}
