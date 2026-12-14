using Sandbox.Animation;
using Sandbox.Mounting;
using Sandbox.Mounting.Source2;
using Sandbox.Resources;
using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class MountedAnimationTests
{
	static byte[] Compile( JsonObject data )
	{
		var writer = new ResourceWriter();
		writer.SetDataBlock( AnimationResourceGuidTests.CompileData( data ) );
		return writer.ToArray();
	}

	[TestMethod]
	public void MountBindsCompressedTracksForADynamicWeaponRig()
	{
		using var defaultWeapon = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create( "default_weapon.skel" );
		using var actor = Skeleton.Builder.AddBone( "root", Transform.Zero )
			.AddSecondarySkeleton( defaultWeapon, "root" ).Create( "player.skel" );
		using var weapon = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create( "alternate_weapon.skel" );
		var reloadData = AnimationResourceGuidTests.ClipData( weapon.ResourcePath );
		using var reload = AnimationLoader.ReadClip( "weapon_reload.anim", Compile( reloadData ), path => path == weapon.ResourcePath ? weapon : null );
		var actorData = AnimationResourceGuidTests.ClipData( actor.ResourcePath );
		actorData["m_secondaryAnimations"] = new JsonArray( "weapon_reload.anim" );
		using var clip = AnimationLoader.ReadClip( "player_reload.anim", Compile( actorData ),
			path => path == actor.ResourcePath ? actor : null, path => path == "weapon_reload.anim" ? reload : null );

		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( 2, clip.FrameCount );
		Assert.AreEqual( 7f, clip.GetLocalTransform( 0.5f, 0 ).Position.x, 0.001f );
		Assert.AreEqual( 7f, reload.GetLocalTransform( 0.5f, 0 ).Position.x, 0.001f );
	}

	[TestMethod]
	public void BuildersBindAWeaponAnimationToItsAttachedRig()
	{
		using var weapon = Skeleton.Builder.AddBone( "slide", Transform.Zero ).Create( "weapon.skel" );
		var actorBuilder = Skeleton.Builder.AddBone( "hand", Transform.Zero );
		Assert.ThrowsException<ArgumentException>( () => actorBuilder.AddSecondarySkeleton( weapon, "missing" ) );
		actorBuilder.AddSecondarySkeleton( weapon, "hand" );
		Assert.ThrowsException<ArgumentException>( () => actorBuilder.AddSecondarySkeleton( weapon, "hand" ) );
		using var actor = actorBuilder.Create( "actor.skel" );
		CollectionAssert.AreEqual( new[] { "weapon.skel" }, actor.SecondarySkeletons.ToArray() );

		var weaponBuilder = Clip.Builder;
		weaponBuilder.Skeleton = weapon;
		using var reload = weaponBuilder.AddFrame( [Transform.Zero] )
			.AddFrame( [new Transform( Vector3.Up * 4 )] ).Create( "reload.anim" );

		var actorClip = Clip.Builder;
		actorClip.Skeleton = actor;
		actorClip.AddFrame( [Transform.Zero] ).AddFrame( [new Transform( Vector3.Forward * 7 )] );
		using var primaryOnly = actorClip.Create( "idle.anim" );
		using var combined = actorClip.AddSecondaryAnimation( reload ).Create( "actor_reload.anim" );
		Assert.IsTrue( combined.IsBound );
		Assert.AreEqual( 7f, combined.GetLocalTransform( 1f, 0 ).Position.x, 0.001f );

		var wrongRig = Clip.Builder;
		wrongRig.Skeleton = actor;
		wrongRig.AddFrame( [Transform.Zero] ).AddSecondaryAnimation( primaryOnly );
		Assert.ThrowsException<InvalidOperationException>( () => wrongRig.Create() );
		actorClip.AddSecondaryAnimation( reload );
		Assert.ThrowsException<InvalidOperationException>( () => actorClip.Create() );
	}

	[TestMethod]
	public void CompressedEventsPreserveGraphMarkersAndGamePayloads()
	{
		using var rig = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create( "events.skel" );
		var data = AnimationResourceGuidTests.ClipData( rig.ResourcePath );
		data["m_events"] = JsonNode.Parse( """
			[
				{ "_class": "CNmFootEvent", "m_flStartTime": { "m_flValue": 0.25 }, "m_flDuration": { "m_flValue": 0.5 }, "m_phase": "RightFootDown" },
				{ "_class": "CNmCustomEvent", "m_flStartTime": { "m_flValue": 0.75 }, "custom": "payload" },
				{ "_class": "CGenericEvent", "m_name": "AE_FOOTSTEP", "m_startTime": 0.5, "m_duration": 0 }
			]
			""" );

		using var clip = AnimationLoader.ReadClip( "mount://test/events.anim", Compile( data ), _ => rig );
		var events = clip.GetEvents<ClipEvent>().ToArray();
		Assert.AreEqual( 2, events.Length );
		Assert.AreEqual( "CNmFootEvent", events[0].Data.Name );
		Assert.AreEqual( "RightFootDown", events[0].Data.Fields["m_phase"].ToString() );
		Assert.AreEqual( 0.25f, events[0].StartTime );
		Assert.AreEqual( 0.5f, events[0].Duration );
		Assert.AreEqual( "payload", events[1].Data.Fields["custom"].ToString() );
		Assert.AreEqual( 4, clip.native.GetNumEvents() );
	}

	[TestMethod]
	public void EmbeddedWeaponClipBindsBothSkeletonsFromBytes()
	{
		const string actorPath = "actors/actor.vnmskel", weaponPath = "weapons/weapon.vnmskel";
		using var weapon = AnimationLoader.ReadSkeleton( "mount://test/weapon.skel", Compile( AnimationResourceGuidTests.SkeletonData() ) );
		var actorData = AnimationResourceGuidTests.SkeletonData();
		actorData["m_secondarySkeletons"] = new JsonArray( new JsonObject { ["m_skeleton"] = weaponPath, ["m_attachToBoneID"] = "root" } );
		using var actor = AnimationLoader.ReadSkeleton( "mount://test/actor.skel", Compile( actorData ), path => path == weaponPath ? weapon : null );
		Assert.AreEqual( 1, actor.SecondarySkeletons.Count );

		var data = AnimationResourceGuidTests.ClipData( actorPath );
		data["m_secondaryAnimations"] = new JsonArray( AnimationResourceGuidTests.ClipData( weaponPath ) );
		var bytes = Compile( data );
		Assert.IsNull( AnimationLoader.ReadClip( "mount://test/missing.anim", bytes, path => path == actorPath ? actor : null ) );
		using var clip = AnimationLoader.ReadClip( "mount://test/buy.anim", bytes, path => path == actorPath ? actor : weapon );
		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( 2, clip.FrameCount );
		Assert.AreEqual( 7f, clip.GetLocalTransform( 0, 0 ).Position.x, 0.001f );
	}
}
