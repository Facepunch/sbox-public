using Sandbox.Animation;
using Sandbox.Mounting;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class MountedAnimationTests
{
	static Dictionary<string, object> Compile( JsonObject data )
	{
		var writer = new ResourceWriter();
		writer.SetDataBlock( AnimationResourceGuidTests.CompileData( data ) );
		return CompiledResource.Read( writer.ToArray() ).ReadData();
	}

	[TestMethod]
	public void MountBindsCompressedTracksForADynamicWeaponRig()
	{
		using var defaultWeapon = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create( "default_weapon.skel" );
		using var actor = Skeleton.Builder.AddBone( "root", Transform.Zero )
			.AddSecondarySkeleton( defaultWeapon, "root" ).Create( "player.skel" );
		using var weapon = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create( "alternate_weapon.skel" );
		var reloadData = AnimationResourceGuidTests.ClipData( weapon.ResourcePath );
		using var reload = CompiledAnimation.CreateClip( "weapon_reload.anim", Compile( reloadData ), weapon );
		var actorData = AnimationResourceGuidTests.ClipData( actor.ResourcePath );
		actorData["m_secondaryAnimations"] = new JsonArray( "weapon_reload.anim" );
		using var clip = CompiledAnimation.CreateClip( "player_reload.anim", Compile( actorData ), actor, reload );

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
		Game.TypeLibrary.AddAssembly( typeof( ProceduralTestEvent ).Assembly, false );
		data["m_events"] = JsonNode.Parse( """
			[
				{ "_class": "CFootEvent", "m_startTime": 0.25, "m_duration": 0.5, "m_phase": 2 },
				{ "_class": "CGenericEvent", "m_name": "AE_MANAGED_EVENT", "m_startTime": 0.25, "m_duration": 0.5,
				  "m_eventData": { "Type": "ResourceTests.ProceduralTestEvent", "Data": "{\"Message\":\"payload\"}" } },
				{ "_class": "CGenericEvent", "m_name": "AE_FOOTSTEP", "m_startTime": 0.5, "m_duration": 0 }
			]
			""" );

		using var clip = CompiledAnimation.CreateClip( "mount://test/events.anim", Compile( data ), rig );
		var events = clip.GetEvents<ProceduralTestEvent>().ToArray();
		Assert.AreEqual( 1, events.Length );
		Assert.AreEqual( "payload", events[0].Data.Message );
		Assert.AreEqual( 0.25f, events[0].StartTime );
		Assert.AreEqual( 0.5f, events[0].Duration );
		Assert.AreEqual( 3, clip.native.GetNumEvents() );
	}

	[TestMethod]
	public void EmbeddedWeaponClipBindsBothSkeletonsFromBytes()
	{
		const string actorPath = "actors/actor.vnmskel", weaponPath = "weapons/weapon.vnmskel";
		using var weapon = CompiledAnimation.CreateSkeleton( "mount://test/weapon.skel", Compile( AnimationResourceGuidTests.SkeletonData() ) );
		var actorData = AnimationResourceGuidTests.SkeletonData();
		actorData["m_secondarySkeletons"] = new JsonArray( new JsonObject { ["m_skeleton"] = weaponPath, ["m_attachToBoneID"] = "root" } );
		using var actor = CompiledAnimation.CreateSkeleton( "mount://test/actor.skel", Compile( actorData ), weapon );
		Assert.AreEqual( 1, actor.SecondarySkeletons.Count );

		var data = AnimationResourceGuidTests.ClipData( actorPath );
		data["m_secondaryAnimations"] = new JsonArray( AnimationResourceGuidTests.ClipData( weaponPath ) );
		var compiled = Compile( data );
		using var missing = CompiledAnimation.CreateClip( "mount://test/missing.anim", compiled, actor );
		Assert.IsNull( missing );
		var embedded = (Dictionary<string, object>)((object[])compiled["m_secondaryAnimations"])[0];
		using var secondary = CompiledAnimation.CreateClip( "mount://test/secondary.anim", embedded, weapon );
		using var clip = CompiledAnimation.CreateClip( "mount://test/buy.anim", compiled, actor, secondary );
		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( 2, clip.FrameCount );
		Assert.AreEqual( 7f, clip.GetLocalTransform( 0, 0 ).Position.x, 0.001f );
	}
}
