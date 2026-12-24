using System;
using System.Collections.Generic;

namespace Sandbox;

[TestClass]
public class BoneCollectionTests
{
	sealed class TestBone( string name ) : BoneCollection.Bone
	{
		public override string Name => name;
	}

	sealed class TestBones( params string[] names ) : BoneCollection
	{
		public override IReadOnlyList<Bone> AllBones { get; } = names.Select( name => (Bone)new TestBone( name ) ).ToArray();
		public override Bone Root => AllBones[0];
	}

	[TestMethod]
	public void StringOverloadsMatchTokenOverloads()
	{
		var bones = new TestBones( "hand", "HAND", "é", null );
		Assert.AreSame( bones.AllBones[0], bones.GetBone( "HAND" ) );
		Assert.AreSame( bones.AllBones[2], bones.GetBone( "é" ) );
		// Tokens fold ASCII letters only, as native does.
		Assert.IsNull( bones.GetBone( "É" ) );
		Assert.IsNull( bones.GetBone( (string)null ) );
		Assert.IsTrue( bones.HasBone( "é" ) );
		Assert.IsNull( bones.GetBone( "missing" ) );
	}

	[TestMethod]
	public void ExistingCollectionSubclassesSupportTokensWithoutNewOverrides()
	{
		var bones = new TestBones( "hand", "HAND" );
		Assert.AreSame( bones.Root, bones.GetBone( (StringToken)"HAND" ) );
		Assert.IsTrue( bones.HasBone( (StringToken)"hand" ) );
		Assert.IsNull( bones.GetBone( default( StringToken ) ) );
		Assert.IsNull( bones.GetBone( (StringToken)"missing" ) );
	}
}
