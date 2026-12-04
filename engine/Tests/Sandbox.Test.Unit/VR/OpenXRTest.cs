using Sandbox.VR;
using Sandbox.VR.OpenXR;
using System;
using System.Linq;

namespace VRTests;

[TestClass]
public class OpenXRTest
{
	const string Actions = """
		{ "action_sets": [ { "name": "default", "localized_name": "Default", "controllers": [ "touch.json", "knuckles.json", "missing.json" ] } ] }
		""";

	const string Touch = """
		{
		  "profile": "/interaction_profiles/oculus/touch_controller",
		  "actions": [
		    { "name": "trigger", "localized_name": "Trigger", "type": "float", "path": "/input/trigger/value" },
		    { "name": "button_a", "localized_name": "Button A", "type": "boolean", "paths": { "/user/hand/right": "/input/a/click", "/user/hand/left": "/input/x/click" } },
		    { "name": "vibration", "type": "vibration", "path": "/output/haptic" }
		  ]
		}
		""";

	// valve_knuckles.json gives one "paths" as a string
	const string Knuckles = """
		{
		  "profile": "/interaction_profiles/valve/index_controller",
		  "actions": [
		    { "name": "trigger", "type": "float", "path": "/input/trigger/value" },
		    { "name": "button_b", "type": "boolean", "paths": "/input/b/click" },
		    { "name": "aim_pose", "type": "pose", "path": "/input/aim/pose" }
		  ]
		}
		""";

	static XrActionManifest Parse( out int warnings )
	{
		var count = 0;
		var manifest = XrActionManifest.Parse( Actions, file => file switch
		{
			"touch.json" => Touch,
			"knuckles.json" => Knuckles,
			_ => null
		}, _ => count++ );

		warnings = count;
		return manifest;
	}

	[TestMethod]
	public void ManifestActionsAreMergedAcrossProfiles()
	{
		var manifest = Parse( out var warnings );

		Assert.AreEqual( "default", manifest.SetName );
		Assert.AreEqual( 1, warnings, "only the missing controller file warns" );
		CollectionAssert.AreEqual( new[] { "trigger", "button_a", "vibration", "button_b", "aim_pose" }, manifest.Actions.Select( a => a.Name ).ToArray() );
		Assert.AreEqual( XrActionType.VibrationOutput, manifest.Actions.First( a => a.Name == "vibration" ).Type );
		Assert.AreEqual( 2, manifest.Profiles.Count );
	}

	[TestMethod]
	public void PathBindsBothHandsAndPathsBindEachHand()
	{
		var touch = Parse( out _ ).Profiles[0];

		CollectionAssert.Contains( touch.Bindings, new XrActionManifest.Binding( "trigger", "/user/hand/left/input/trigger/value" ) );
		CollectionAssert.Contains( touch.Bindings, new XrActionManifest.Binding( "trigger", "/user/hand/right/input/trigger/value" ) );
		CollectionAssert.Contains( touch.Bindings, new XrActionManifest.Binding( "button_a", "/user/hand/right/input/a/click" ) );
		CollectionAssert.Contains( touch.Bindings, new XrActionManifest.Binding( "button_a", "/user/hand/left/input/x/click" ) );
		Assert.AreEqual( 6, touch.Bindings.Count );
	}

	[TestMethod]
	public void PathsAsAStringIsReadAsPath()
	{
		var knuckles = Parse( out _ ).Profiles[1];

		CollectionAssert.Contains( knuckles.Bindings, new XrActionManifest.Binding( "button_b", "/user/hand/left/input/b/click" ) );
		CollectionAssert.Contains( knuckles.Bindings, new XrActionManifest.Binding( "button_b", "/user/hand/right/input/b/click" ) );
	}

	[TestMethod]
	public void ShippedManifestParses()
	{
		var folder = System.IO.Path.Combine( FindGameFolder(), "core", "cfg", "fpxr" );
		var warnings = new System.Collections.Generic.List<string>();
		var manifest = XrActionManifest.Parse( System.IO.File.ReadAllText( System.IO.Path.Combine( folder, "actions.json" ) ),
			file => System.IO.File.ReadAllText( System.IO.Path.Combine( folder, file ) ), warnings.Add );

		Assert.AreEqual( 0, warnings.Count, string.Join( "\n", warnings ) );
		foreach ( var name in new[] { "grip", "trigger", "joystick", "button_a", "button_b", "joystick_button", "hand_pose", "aim_pose", "vibration" } )
			Assert.IsTrue( manifest.Actions.Any( a => a.Name == name ), name );
	}

	static string FindGameFolder()
	{
		var dir = new System.IO.DirectoryInfo( AppContext.BaseDirectory );
		while ( dir is not null && !System.IO.Directory.Exists( System.IO.Path.Combine( dir.FullName, "game", "core", "cfg" ) ) ) dir = dir.Parent;
		Assert.IsNotNull( dir, "repository root" );
		return System.IO.Path.Combine( dir.FullName, "game" );
	}

	[TestMethod]
	public void SymmetricProjectionMatchesTangents()
	{
		var fov = new XrFovf { angleLeft = -MathF.PI / 4, angleRight = MathF.PI / 4, angleUp = MathF.PI / 4, angleDown = -MathF.PI / 4 };
		var m = VRSystem.GetProjectionMatrix( fov, 1, 1000 )._numerics;

		Assert.AreEqual( 1f, m.M11, 1e-5f );
		Assert.AreEqual( 1f, m.M22, 1e-5f );
		Assert.AreEqual( 0f, m.M13, 1e-5f, "no off-axis shift" );
		Assert.AreEqual( 90f, VRSystem.HorizontalFieldOfView( fov ), 1e-3f );
	}

	[TestMethod]
	public void AsymmetricProjectionShiftsTheCentre()
	{
		// An eye seeing further outwards than inwards, as a headset's do
		var fov = new XrFovf { angleLeft = -0.9f, angleRight = 0.7f, angleUp = 0.8f, angleDown = -0.8f };
		var m = VRSystem.GetProjectionMatrix( fov, 1, 1000 )._numerics;

		var tanL = MathF.Tan( -0.9f );
		var tanR = MathF.Tan( 0.7f );
		Assert.AreEqual( (tanR + tanL) / (tanR - tanL), m.M13, 1e-5f );
		Assert.IsTrue( m.M13 < 0 );
	}

	[TestMethod]
	public void EyesAreOneIpdApart()
	{
		// OpenXR tracking space: y up, -z forward, metres. Eyes 64mm apart, 1.7m up
		var left = new XrPosef { orientation = new XrQuaternionf { w = 1 }, position = new XrVector3f { x = -0.032f, y = 1.7f } };
		var right = new XrPosef { orientation = new XrQuaternionf { w = 1 }, position = new XrVector3f { x = 0.032f, y = 1.7f } };

		var leftEye = VRSystem.ToTrackedPose( left ).GetTransform();
		var rightEye = VRSystem.ToTrackedPose( right ).GetTransform();
		var head = VRSystem.HeadFromEyes( leftEye, rightEye );

		var camera = new Transform( new Vector3( 100, 200, 64 ), Rotation.FromYaw( 90 ) );
		var l = VRSystem.EyeTransform( camera, head, leftEye, 1.0f );
		var r = VRSystem.EyeTransform( camera, head, rightEye, 1.0f );

		var ipd = 0.064f.MeterToInch();
		Assert.AreEqual( ipd, l.Position.Distance( r.Position ), 1e-3f );
		Assert.AreEqual( camera.Position.x, ((l.Position + r.Position) / 2).x, 1e-3f );

		// Facing +y (yaw 90), the left eye is towards -x
		Assert.IsTrue( l.Position.x < r.Position.x );

		// Half the world scale doubles the eyes' separation
		var big = VRSystem.EyeTransform( camera, head, leftEye, 0.5f ).Position.Distance( VRSystem.EyeTransform( camera, head, rightEye, 0.5f ).Position );
		Assert.AreEqual( ipd * 2, big, 1e-3f );
	}

	[TestMethod]
	public void ControllersAreNamedFromInteractionProfiles()
	{
		Assert.AreEqual( VRSystem.TrackedControllerType.MetaTouch, VRSystem.ControllerTypeFromString( "/interaction_profiles/oculus/touch_controller" ) );
		Assert.AreEqual( VRSystem.TrackedControllerType.ValveKnuckles, VRSystem.ControllerTypeFromString( "/interaction_profiles/valve/index_controller" ) );
		Assert.AreEqual( VRSystem.TrackedControllerType.HTCVive, VRSystem.ControllerTypeFromString( "/interaction_profiles/htc/vive_controller" ) );
		Assert.AreEqual( VRSystem.TrackedControllerType.Unknown, VRSystem.ControllerTypeFromString( null ) );
		Assert.AreEqual( VRSystem.TrackedControllerType.Unknown, VRSystem.ControllerTypeFromString( "/interaction_profiles/khr/simple_controller" ) );
	}

	[TestMethod]
	public void VulkanExtensionListsAreSplitOnSpaces()
	{
		CollectionAssert.AreEqual( new[] { "VK_KHR_external_memory", "VK_KHR_win32_keyed_mutex" }, XrRuntime.SplitExtensions( " VK_KHR_external_memory  VK_KHR_win32_keyed_mutex " ).ToArray() );
		Assert.AreEqual( 0, XrRuntime.SplitExtensions( "" ).Count );
	}

	[TestMethod]
	public void SymmetricEyeProjectionIsBorealisPerspective()
	{
		// Borealis's own perspective for the same field of view, near and far, on a square viewport
		var view = new Borealis.RenderView { FieldOfView = 90, ZNear = 4, ZFar = 5000, Viewport = new Rect( 0, 0, 1000, 1000 ) };
		view.Update();

		var fov = new XrFovf { angleLeft = -MathF.PI / 4, angleRight = MathF.PI / 4, angleUp = MathF.PI / 4, angleDown = -MathF.PI / 4 };
		var eye = Borealis.RenderView.FromEngineProjection( VRSystem.GetProjectionMatrix( fov, 4, 5000 ) )._numerics;
		var expected = view.ViewToProjection._numerics;

		Assert.AreEqual( expected.M11, eye.M11, 1e-4f );
		Assert.AreEqual( expected.M22, eye.M22, 1e-4f );
		Assert.AreEqual( expected.M33, eye.M33, 1e-6f, "depth scale" );
		Assert.AreEqual( expected.M34, eye.M34, 1e-6f, "w from view depth" );
		Assert.AreEqual( expected.M43, eye.M43, 1e-3f, "depth offset" );
		Assert.AreEqual( 0f, eye.M31, 1e-6f );
		Assert.AreEqual( 0f, eye.M32, 1e-6f );
	}

	[TestMethod]
	public void VelocitiesTurnLikePositions()
	{
		// Forward in OpenXR is -z; the engine's is +x. Up is y there, z here
		var forward = VRSystem.ToEngineVector( new XrVector3f { z = -1 } );
		var up = VRSystem.ToEngineVector( new XrVector3f { y = 1 } );
		var right = VRSystem.ToEngineVector( new XrVector3f { x = 1 } );

		Assert.AreEqual( new Vector3( 1, 0, 0 ), forward );
		Assert.AreEqual( new Vector3( 0, 0, 1 ), up );
		Assert.AreEqual( new Vector3( 0, -1, 0 ), right );

		// A position moved by a velocity lands where GetTransform puts the moved pose
		var pose = new Facepunch.XR.TrackedDevicePose { posx = 0.1f, posy = 1.5f, posz = -0.3f, rotw = 1 };
		var moved = pose with { posx = 0.1f + 0.2f, posz = -0.3f - 0.4f };
		var delta = moved.GetTransform().Position - pose.GetTransform().Position;
		var velocity = VRSystem.ToEngineVector( new XrVector3f { x = 0.2f, z = -0.4f } ) * 1f.MeterToInch();
		Assert.AreEqual( 0f, delta.Distance( velocity ), 1e-3f );

		// A turn about the up axis reads as yaw, and nothing reads as a turn when still
		Assert.AreEqual( 90f, VRSystem.ToAnglesPerSecond( new Vector3( 0, 0, 90 ) ).yaw, 0.1f );
		Assert.AreEqual( Angles.Zero, VRSystem.ToAnglesPerSecond( Vector3.Zero ) );
	}

	[TestMethod]
	public void EyeSizeFollowsTheRenderScale()
	{
		var recommended = new Vector2Int( 2000, 2200 );
		var max = new Vector2Int( 3000, 3000 );

		Assert.AreEqual( recommended, VRSystem.EyeSizeFor( recommended, max, 1.0f ) );
		Assert.AreEqual( new Vector2Int( 1000, 1100 ), VRSystem.EyeSizeFor( recommended, max, 0.5f ) );
		Assert.AreEqual( new Vector2Int( 1000, 1100 ), VRSystem.EyeSizeFor( recommended, max, 0.1f ), "below 0.5 is 0.5" );
		Assert.AreEqual( new Vector2Int( 3000, 3000 ), VRSystem.EyeSizeFor( recommended, max, 2.0f ), "no bigger than the runtime allows" );
		Assert.AreEqual( new Vector2Int( 4000, 4400 ), VRSystem.EyeSizeFor( recommended, default, 2.0f ), "no limit when the runtime gives none" );
	}

	[TestMethod]
	public void BothEyesSeeTheUnionOfTheirFields()
	{
		var left = new XrFovf { angleLeft = -0.9f, angleRight = 0.7f, angleUp = 0.8f, angleDown = -0.85f };
		var right = new XrFovf { angleLeft = -0.7f, angleRight = 0.9f, angleUp = 0.82f, angleDown = -0.8f };
		var both = VRSystem.UnionFov( left, right );

		Assert.AreEqual( -0.9f, both.angleLeft );
		Assert.AreEqual( 0.9f, both.angleRight );
		Assert.AreEqual( 0.82f, both.angleUp );
		Assert.AreEqual( -0.85f, both.angleDown );
	}

	[TestMethod]
	public void EyeDepthReadsAsReverseZInMetres()
	{
		// 4 and 4000 inches, at twice the world scale: half as far in the room
		var info = VRSystem.DepthInfo( default, 4, 4000, 2 );

		Assert.AreEqual( XrStructureType.CompositionLayerDepthInfoKHR, info.type );
		Assert.AreEqual( Borealis.RenderSystem.MainWorldMinZ, info.minDepth );
		Assert.AreEqual( 1.0f, info.maxDepth );
		Assert.AreEqual( 2000f.InchToMeter(), info.nearZ, 1e-4f, "the far plane is at the low end of the range" );
		Assert.AreEqual( 2f.InchToMeter(), info.farZ, 1e-6f, "the near plane is at depth 1" );

		// Read as OpenXR reads depth, a Borealis reverse-Z value lands back at its distance
		const float near = 4, far = 4000, distance = 120;
		var reversed = near * (far - distance) / (distance * (far - near));
		var stored = Borealis.RenderSystem.MainWorldMinZ + reversed * (1 - Borealis.RenderSystem.MainWorldMinZ);
		var t = (stored - info.minDepth) / (info.maxDepth - info.minDepth);
		var read = info.nearZ * info.farZ / (info.farZ + t * (info.nearZ - info.farZ));
		Assert.AreEqual( (distance / 2).InchToMeter(), read, 1e-3f );
	}

	[TestMethod]
	public void EyeUpscalingIsItsOwn()
	{
		var (upscaling, scale) = (VRSystem.Upscaling, VRSystem.UpscalingScale);
		try
		{
			VRSystem.Upscaling = 0;
			Assert.IsNull( VRSystem.EyeUpscaling );

			VRSystem.Upscaling = 2;
			VRSystem.UpscalingScale = 0.1f;
			Assert.AreEqual( (BorealisVulkanUpscaler.Mode.Fsr1, BorealisVulkanUpscaler.QualityScale( 0 )), VRSystem.EyeUpscaling );

			VRSystem.Upscaling = 9;
			VRSystem.UpscalingScale = 0.5f;
			Assert.AreEqual( (BorealisVulkanUpscaler.Mode.Dlss, 0.5f), VRSystem.EyeUpscaling );
		}
		finally
		{
			(VRSystem.Upscaling, VRSystem.UpscalingScale) = (upscaling, scale);
		}
	}
}
