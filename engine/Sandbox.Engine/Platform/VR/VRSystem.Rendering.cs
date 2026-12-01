using Facepunch.XR;
using Sandbox.VR.OpenXR;

namespace Sandbox.VR;

internal static partial class VRSystem
{
	/// <summary>
	/// One eye of a frame: its pose in the tracking space, as the runtime predicted it for the frame's display time, and its
	/// field of view. The pose is also what the frame submits, so the compositor reprojects against what was drawn.
	/// </summary>
	internal struct EyeView
	{
		public XrPosef Pose;
		public XrFovf Fov;

		public readonly Transform Transform => ToTrackedPose( Pose ).GetTransform();
	}

	internal static TrackedDevicePose ToTrackedPose( in XrPosef pose ) => new()
	{
		posx = pose.position.x,
		posy = pose.position.y,
		posz = pose.position.z,
		rotx = pose.orientation.x,
		roty = pose.orientation.y,
		rotz = pose.orientation.z,
		rotw = pose.orientation.w,
	};

	/// <summary>
	/// An off-axis projection from the four tangents of an eye's field of view, in rows, to be transposed into the engine's
	/// convention for an override projection: depth 0 at <paramref name="near"/> and 1 at <paramref name="far"/>, which
	/// Borealis reverses (<c>RenderView.FromEngineProjection</c>). fpxr's had the last two depth terms swapped, putting the
	/// near plane at 1 unit and the far plane at infinity whatever the camera asked.
	/// </summary>
	internal static Matrix CreateProjection( float tanL, float tanR, float tanU, float tanD, float near, float far )
	{
		var range = far - near;
		return new Matrix(
			2f / (tanR - tanL), 0f, 0f, 0f,
			0f, 2f / (tanU - tanD), 0f, 0f,
			(tanR + tanL) / (tanR - tanL), (tanU + tanD) / (tanU - tanD), -far / range, -1f,
			0f, 0f, -far * near / range, 0f
		);
	}

	internal static Matrix GetProjectionMatrix( in XrFovf fov, float znear, float zfar )
	{
		return CreateProjection( MathF.Tan( fov.angleLeft ), MathF.Tan( fov.angleRight ), MathF.Tan( fov.angleUp ), MathF.Tan( fov.angleDown ), znear, zfar ).Transpose();
	}

	/// <summary>
	/// What both eyes see together, from the head: the outer edge of each side. Shadow cascades fit to it serve both eyes.
	/// </summary>
	internal static XrFovf UnionFov( in XrFovf left, in XrFovf right ) => new()
	{
		angleLeft = MathF.Min( left.angleLeft, right.angleLeft ),
		angleRight = MathF.Max( left.angleRight, right.angleRight ),
		angleUp = MathF.Max( left.angleUp, right.angleUp ),
		angleDown = MathF.Min( left.angleDown, right.angleDown ),
	};

	/// <summary>The horizontal field of view in degrees, which the renderer still measures screen sizes with.</summary>
	internal static float HorizontalFieldOfView( in XrFovf fov ) => (fov.angleRight - fov.angleLeft).RadianToDegree();

	/// <summary>The head: halfway between the eyes, looking between them.</summary>
	internal static Transform HeadFromEyes( in Transform left, in Transform right )
	{
		var position = (left.Position + right.Position) / 2.0f;
		var rotation = Rotation.Slerp( left.Rotation, right.Rotation, 0.5f );

		return new Transform( position, rotation );
	}

	/// <summary>
	/// Where an eye draws from: the camera, which a game puts on the head (a <c>VRTrackedObject</c>), moved by the eye's
	/// offset from the head, both in tracking space. The offset shrinks or grows with the world scale, as the IPD does.
	/// fpxr moved each eye by the whole IPD along the camera's left or right; each eye takes its own half here.
	/// </summary>
	internal static Transform EyeTransform( in Transform camera, in Transform head, in Transform eye, float worldScale )
	{
		var local = head.ToLocal( eye );
		local.Position /= worldScale;
		local.Scale = 1.0f;

		var world = camera.WithScale( 1.0f ).ToWorld( local );
		world.Scale = 1.0f;
		return world;
	}
}
