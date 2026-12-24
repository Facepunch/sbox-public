using System;
using NativeEngine;

namespace ResourceTests;

[TestClass]
public class BoneTokenTests
{
	static Model CreateModel( string child = "hand", float height = 8 ) => Model.Builder
		.AddBone( "root", Vector3.Zero, Rotation.Identity )
		.AddBone( child, Vector3.Up * height, Rotation.Identity, "root" )
		.Create();

	[TestMethod]
	public void TokensResolveNativeAndManagedSkeletonsConsistently()
	{
		var model = CreateModel();
		foreach ( var bone in model.Bones.AllBones )
		{
			Assert.AreSame( bone, model.Bones.GetBone( bone.NameToken ) );
			Assert.AreSame( bone, model.Bones.GetBone( (StringToken)bone.Name.ToUpperInvariant() ) );
			Assert.AreEqual( bone.Index, model.FindBoneIndex( bone.NameToken ) );
			Assert.AreEqual( bone.LocalTransform, model.GetBoneTransform( bone.NameToken ) );
		}
		Assert.IsNull( model.Bones.GetBone( (StringToken)"absent" ) );
		Assert.IsNull( model.Bones.GetBone( default( StringToken ) ) );
		Assert.AreEqual( Transform.Zero, model.GetBoneTransform( (StringToken)"absent" ) );
	}

	[TestMethod]
	public void UnicodeBoneTokensMatchNativeSkeletons()
	{
		var model = Model.Builder
			.AddBone( "root", Vector3.Zero, Rotation.Identity )
			.AddBone( "épaule_R", Vector3.Up, Rotation.Identity, "root" )
			.AddBone( "左腕", Vector3.Left, Rotation.Identity, "root" )
			.AddBone( "右腕", Vector3.Right, Rotation.Identity, "root" )
			.Create();

		Assert.AreNotEqual( new StringToken( "Épaule_R" ), new StringToken( "épaule_R" ) );
		foreach ( var name in new[] { "épaule_r", "左腕", "右腕" } )
		{
			var bone = model.Bones.GetBone( name );
			Assert.IsNotNull( bone, name );
			var token = new StringToken( name );
			Assert.AreEqual( bone.Index, model.FindBoneIndex( token ), name );
			Assert.AreSame( bone, model.Bones.GetBone( bone.NameToken ), name );
			Assert.IsTrue( model.TryGetBoneTransform( token, out var tx ), name );
			Assert.AreEqual( bone.LocalTransform, tx, name );
		}
	}

	[TestMethod]
	public void MovieTracksKeepOrdinalNameMatching()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var renderer = scene.CreateObject().AddComponent<SkinnedModelRenderer>( false );
			renderer.Model = CreateModel( "épaule" );
			var accessor = new Sandbox.MovieMaker.Properties.BoneAccessor( renderer );
			Assert.IsTrue( accessor.HasBone( "ÉPAULE" ) );
			Assert.IsFalse( accessor.HasBone( "epaule" ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void ConcurrentFirstLookupsShareOneSkeleton()
	{
		var model = CreateModel();
		var results = new BoneCollection.Bone[64];
		System.Threading.Tasks.Parallel.For( 0, results.Length, i => results[i] = model.Bones.GetBone( (StringToken)"hand" ) );
		Assert.IsNotNull( results[0] );
		foreach ( var bone in results )
		{
			Assert.AreSame( results[0], bone );
			Assert.IsTrue( model.ContainsBone( bone ) );
		}
	}

	[TestMethod]
	public void RetainedTokensFollowReloadedSkeletonsAndOldBonesAreRejected()
	{
		var model = CreateModel();
		var replacement = Model.Builder
			.AddBone( "root", Vector3.Zero, Rotation.Identity )
			.AddBone( "other", Vector3.Up, Rotation.Identity, "root" )
			.AddBone( "hand", Vector3.Up * 32, Rotation.Identity, "root" ).Create();
		StringToken hand = "hand";
		var oldBones = model.Bones;
		var oldBone = oldBones.GetBone( hand );
		var original = model.native;
		try
		{
			model.native = replacement.native;
			model.OnReloaded();
			var current = model.Bones.GetBone( hand );
			Assert.IsNotNull( current );
			Assert.AreNotEqual( oldBone.Index, current.Index );
			Assert.AreEqual( Vector3.Up * 32, current.LocalTransform.Position );
			Assert.IsFalse( model.ContainsBone( oldBone ) );
			Assert.IsTrue( model.ContainsBone( current ) );
			// A retained collection still describes the original skeleton, even for folded literals.
			Assert.AreSame( oldBone, oldBones.GetBone( "hand" ) );
			Assert.AreSame( oldBone, oldBones.GetBone( hand ) );
			Assert.IsTrue( oldBones.HasBone( hand ) );
			Assert.IsFalse( oldBones.HasBone( "other" ) );
			Assert.IsFalse( oldBones.HasBone( (StringToken)"other" ) );
		}
		finally
		{
			model.native = original;
			model.OnReloaded();
		}
	}

	[TestMethod]
	public void NativeTokenReadsDistinguishIdentityFromMissingAndFollowModelChanges()
	{
		var model = CreateModel();
		var replacement = CreateModel( "other", 24 );
		var instance = ModelAnimationInstance.Create();
		try
		{
			instance.SetModel( model.native, Transform.Zero );
			Assert.IsTrue( instance.TryGetWorldSpaceRenderBoneTransform( "root", out var world ) );
			Assert.AreEqual( Transform.Zero, world );
			Assert.IsTrue( instance.TryGetLocalSpaceRenderBoneTransform( "root", out var local ) );
			Assert.AreEqual( Transform.Zero, local );
			Assert.IsTrue( instance.TryGetWorldSpaceAnimationTransform( "root", out var animation ) );
			Assert.AreEqual( Transform.Zero, animation );
			Assert.IsTrue( instance.TryGetWorldSpaceRenderBoneTransform( "HAND", out world ) );
			Assert.AreEqual( Vector3.Up * 8, world.Position );

			foreach ( var missing in new StringToken[] { "absent", default } )
			{
				Assert.IsFalse( instance.TryGetWorldSpaceRenderBoneTransform( missing, out world ) );
				Assert.AreEqual( Transform.Zero, world );
				Assert.IsFalse( instance.TryGetLocalSpaceRenderBoneTransform( missing, out local ) );
				Assert.AreEqual( Transform.Zero, local );
				Assert.IsFalse( instance.TryGetWorldSpaceAnimationTransform( missing, out animation ) );
				Assert.AreEqual( Transform.Zero, animation );
			}

			instance.SetModel( replacement.native, Transform.Zero );
			Assert.IsFalse( instance.TryGetWorldSpaceRenderBoneTransform( "hand", out _ ) );
			Assert.IsTrue( instance.TryGetWorldSpaceRenderBoneTransform( "other", out world ) );
			Assert.AreEqual( Vector3.Up * 24, world.Position );
		}
		finally
		{
			instance.Destroy();
		}
	}
}
