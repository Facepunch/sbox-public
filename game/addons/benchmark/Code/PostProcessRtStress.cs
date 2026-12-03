using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Lifts a post-process scene's measured frametime well above the noise floor WITHOUT a global
/// resolution change. Post-process is a fixed per-pixel, screen-space pass, so scaling the object
/// grid does nothing (unlike the object-count scaling the other scenes use). Instead this spawns N
/// extra cameras that each render the scene into a high-res (default 4K) render target, each carrying
/// the SAME post-process effect the main camera has — it clones the main camera GameObject, which
/// holds the effect and its exact settings.
///
/// The engine renders every active camera each frame (Scene.Render iterates all cameras), and a
/// camera with a RenderTarget renders to it at CustomSize resolution with its own post-process
/// chain. So the frame's cost becomes: main + N x (4K scene render + effect) — a big, stable number,
/// entirely inside the benchmark package (no engine/resolution change).
///
/// Note: each extra camera renders the whole scene, so the number includes N x base scene render as
/// well as the effect; the post-process scenes keep a deliberately light grid so the 4K effect pass
/// dominates. Tune ExtraCameras/Resolution per scene after measuring.
/// </summary>
public sealed class PostProcessRtStress : Component
{
	[Property] public int ExtraCameras { get; set; } = 4;
	[Property] public Vector2 Resolution { get; set; } = new Vector2( 3840, 2160 );

	readonly List<GameObject> _clones = new();
	readonly List<Texture> _targets = new();

	// Deferred to OnStart (not OnEnabled): during scene load OnEnabled can run before the main camera
	// GameObject is present/enabled, so the source lookup came back empty and nothing was spawned.
	// By OnStart the whole scene is loaded and Scene.Camera is resolved.
	protected override void OnStart()
	{
		// The scene's real camera — prefer the resolved main camera, else any camera not on this GO.
		var source = Scene.Camera;
		if ( source is null || source.GameObject == GameObject )
			source = Scene.GetAllComponents<CameraComponent>().FirstOrDefault( c => c.GameObject != GameObject );
		if ( source is null )
		{
			Log.Warning( "PostProcessRtStress: no source camera found in scene." );
			return;
		}

		for ( int i = 0; i < ExtraCameras; i++ )
		{
			var rt = Texture.CreateRenderTarget( $"pp_stress_{i}", ImageFormat.RGBA8888, Resolution );
			_targets.Add( rt );

			// Clone the camera GameObject (brings the post-process effect + settings with it), then
			// redirect it into the render target so it renders the scene at 4K instead of to screen.
			var clone = source.GameObject.Clone( source.GameObject.WorldTransform, null, true, $"PP RT Camera {i}" );
			var cam = clone.Components.Get<CameraComponent>();
			cam.RenderTarget = rt;
			cam.CustomSize = Resolution;

			_clones.Add( clone );
		}

		Log.Info( $"PostProcessRtStress: spawned {_clones.Count} extra cameras @ {Resolution.x}x{Resolution.y}" );
	}

	protected override void OnDisabled()
	{
		foreach ( var c in _clones )
			c?.Destroy();
		_clones.Clear();

		foreach ( var t in _targets )
			t?.Dispose();
		_targets.Clear();
	}
}
