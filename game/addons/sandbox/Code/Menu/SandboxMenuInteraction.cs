using Sandbox.Utility;

namespace Sandbox.Menu;

/// <summary>
/// Handles mouse raycasting, hover highlight outlines, click-to-push, left-drag carry and throw,
/// scroll-wheel depth control, air-swipe gusts, and right-click punts/shockwave pulses.
/// </summary>
public sealed class SandboxMenuInteraction : Component
{
	[Property] public SandboxMenuScene MenuScene { get; set; }
	[Property] public CameraComponent MenuCamera { get; set; }

	public bool IsHoveringProp => _hoveredProp.IsValid();
	public bool IsHoveringButton => _hoveredButton.IsValid();
	public bool IsDraggingProp => _grabbedProp.IsValid();

	private const string BeamMaterialPath = "weapons/physgun/physgun_beam.vmat";
	private const string GrabEffectPrefabPath = "/weapons/physgun/effects/grab.prefab";
	private const string BeamStartSoundPath = "weapons/physgun/sounds/physgun.shoot.start.sound";
	private const string BeamLoopSoundPath = "weapons/physgun/sounds/physgun.active.loop.sound";
	private const string BeamEndSoundPath = "weapons/physgun/sounds/physgun.shoot.end.sound";
	private const string GravPushSoundPath = "weapons/physgun/sounds/gravgun.shoot.launch.sound";
	private const string UndoSoundPath = "sounds/ui/ui.undo.sound";

	private HighlightOutline _outline;
	private MenuFloatingProp _hoveredProp;
	private MenuWarehouseButton _hoveredButton;
	private MenuFloatingProp _grabbedProp;
	private Rigidbody _grabbedBody;
	private Vector3 _grabLocalOffset;
	private Vector3 _grabLocalNormal;
	private Vector3 _grabHitWorld;
	private float _grabDistance;
	private Vector2 _pressMousePos;
	private TimeSince _sincePressed;
	private bool _wasDragged;
	private Vector3 _lastTargetWorld;
	private Vector3 _throwVelocity;
	private bool _pointerInside;
	private bool _stageActive = true;
	private bool _swipingAir;
	private Vector2 _lastMousePos;
	private GameObject _beamObject;
	private LineRenderer _beamRenderer;
	private GameObject _grabEffect;
	private Vector3.SpringDamped _beamMidSpring = new( 0, 0 );
	private float _prevBeamDistance;
	private SoundHandle _beamLoopSound;
	private Color? _appliedBeamColor;

	public void SetStageActive( bool active )
	{
		_stageActive = active;
		if ( active )
			return;

		ReleaseGrab();
		_swipingAir = false;
		ClearHover();
	}

	protected override void OnStart()
	{
		MenuScene ??= Scene.GetAllComponents<SandboxMenuScene>().FirstOrDefault();
		MenuCamera ??= Scene.Camera ?? Scene.GetAllComponents<CameraComponent>().FirstOrDefault();

		_outline = GameObject.AddComponent<HighlightOutline>();
		_outline.OverrideTargets = true;
		_outline.Targets = [];
		_outline.Width = 0.25f;
		_outline.Color = new Color( 0.65f, 0.9f, 1f, 0.85f );
		_outline.ObscuredColor = Color.Transparent;
		_outline.InsideColor = Color.Transparent;
		_outline.InsideObscuredColor = Color.Transparent;
		_outline.Enabled = false;

		EnsureBeam();
	}

	protected override void OnDisabled()
	{
		ReleaseGrab( playReleaseSound: false );
		_swipingAir = false;
		ClearHover();
	}

	protected override void OnDestroy()
	{
		ReleaseGrab( playReleaseSound: false );
	}

	protected override void OnUpdate()
	{
		if ( !_stageActive || (MenuScene.IsValid() && !MenuScene.IsSceneReady) )
		{
			ReleaseGrab();
			_swipingAir = false;
			ClearHover();
			UpdateOutline();
			return;
		}

		if ( !Input.Suppressed )
		{
			if ( Input.Pressed( "reload" ) || Input.Pressed( "undo" ) || Input.Keyboard.Pressed( "R" ) || Input.Keyboard.Pressed( "Z" ) )
			{
				ReleaseGrab( playReleaseSound: false );
				MenuScene?.ResetProps();
				Sound.Play( UndoSoundPath );
			}

			if ( Input.Keyboard.Pressed( "G" ) )
				MenuScene?.ToggleGravity();
		}

		UpdateHover();
		UpdateOutline();
	}

	protected override void OnPreRender()
	{
		UpdateBeamVisual();
	}

	protected override void OnFixedUpdate()
	{
		if ( !_grabbedProp.IsValid() || !_grabbedBody.IsValid() || !MenuCamera.IsValid() )
			return;

		var dt = Time.Delta;
		if ( dt <= 0f )
			return;

		if ( !_wasDragged && (_sincePressed > 0.16f || Mouse.Position.Distance( _pressMousePos ) > 6f) )
		{
			_wasDragged = true;
		}

		var ray = MenuCamera.ScreenPixelToRay( Mouse.Position );
		var targetWorld = ray.Project( _grabDistance );

		// Keep grabbed props above the Flatgrass floor.
		targetWorld.z = MathF.Max( targetWorld.z, 24f );

		var anchorWorld = _grabbedBody.WorldTransform.PointToWorld( _grabLocalOffset );
		var pull = targetWorld - anchorWorld;

		var desiredVel = (pull * 14f).ClampLength( 1850f );
		_grabbedBody.Sleeping = false;
		_grabbedBody.Velocity = Vector3.Lerp( _grabbedBody.Velocity, desiredVel, (dt * 18f).Clamp( 0f, 1f ) );
		_grabbedBody.AngularVelocity *= MathF.Pow( 0.12f, dt );

		// Apply gentle torque from off-center pull so grabbing a corner pivots naturally.
		var offsetFromCenter = anchorWorld - _grabbedBody.WorldPosition;
		var torque = Vector3.Cross( offsetFromCenter, pull ) * 0.015f;
		_grabbedBody.AngularVelocity += torque * dt;

		var instantVel = (targetWorld - _lastTargetWorld) / dt;
		_throwVelocity = Vector3.Lerp( _throwVelocity, instantVel, (dt * 12f).Clamp( 0f, 1f ) );
		_lastTargetWorld = targetWorld;

		_grabbedProp.MarkDisturbed();
	}

	public void HandleMouseDown( MouseButtons button, Vector2 screenPos )
	{
		_pointerInside = true;
		_lastMousePos = screenPos;

		if ( !_stageActive || !MenuCamera.IsValid() || (MenuScene.IsValid() && !MenuScene.IsSceneReady) )
			return;

		if ( button == MouseButtons.Left )
		{
			var hitButton = TraceButton( screenPos, out var warehouseButton, out var buttonTr );
			var hitProp = TraceProp( screenPos, out var prop, out var body, out var propTr );

			if ( hitButton && (!hitProp || buttonTr.Distance <= propTr.Distance + 40f) )
			{
				warehouseButton.Press();
				return;
			}

			if ( hitProp )
			{
				BeginGrab( prop, body, propTr, screenPos );
			}
			else
			{
				_swipingAir = true;
			}
		}
		else if ( button == MouseButtons.Right )
		{
			HandleRightClick( screenPos );
		}
	}

	public void HandleMouseUp( MouseButtons button, Vector2 screenPos )
	{
		if ( button != MouseButtons.Left )
			return;

		_swipingAir = false;

		if ( !_grabbedProp.IsValid() || !_grabbedBody.IsValid() )
		{
			ReleaseGrab();
			return;
		}

		if ( !_wasDragged && MenuCamera.IsValid() )
		{
			// Crisp click/tap push at the clicked surface point.
			var ray = MenuCamera.ScreenPixelToRay( screenPos );
			var impulse = ray.Forward * (_grabbedBody.Mass.Clamp( 8f, 350f ) * 360f);
			_grabbedBody.Sleeping = false;
			_grabbedBody.ApplyImpulseAt( _grabHitWorld, impulse );
			_grabbedProp.MarkDisturbed();
		}
		else
		{
			// Throw along smoothed drag velocity.
			_grabbedBody.Sleeping = false;
			_grabbedBody.Velocity = _throwVelocity.ClampLength( 1650f );
			_grabbedProp.MarkDisturbed();
		}

		ReleaseGrab( playReleaseSound: true );
	}

	public void HandleMouseMove( Vector2 screenPos )
	{
		_pointerInside = true;

		if ( _swipingAir && !_grabbedProp.IsValid() && MenuCamera.IsValid() )
		{
			var delta = screenPos - _lastMousePos;
			if ( delta.LengthSquared > 4f )
			{
				ApplyAirBrush( screenPos, delta );
			}
		}

		_lastMousePos = screenPos;
	}

	public void HandleMouseWheel( Vector2 delta )
	{
		if ( !_grabbedProp.IsValid() )
			return;

		_grabDistance = (_grabDistance - delta.y * 95f).Clamp( 120f, 4600f );
	}

	public void HandlePointerLeave()
	{
		_pointerInside = false;
		_swipingAir = false;
		ClearHover();

		if ( _grabbedProp.IsValid() )
			ReleaseGrab();
	}

	private void BeginGrab( MenuFloatingProp prop, Rigidbody body, SceneTraceResult tr, Vector2 screenPos )
	{
		ReleaseGrab();

		_grabbedProp = prop;
		_grabbedBody = body;
		_grabHitWorld = tr.HitPosition;
		_grabLocalOffset = body.WorldTransform.PointToLocal( tr.HitPosition );
		_grabLocalNormal = body.WorldTransform.NormalToLocal( tr.Normal );
		_grabDistance = tr.Distance.Clamp( 120f, 4600f );
		_pressMousePos = screenPos;
		_sincePressed = 0f;
		_wasDragged = false;
		_lastTargetWorld = tr.HitPosition;
		_throwVelocity = Vector3.Zero;

		_grabbedProp.IsGrabbed = true;
		_grabbedProp.MarkDisturbed();

		PlayLocalSound( BeamStartSoundPath );
		_beamLoopSound = PlayLocalSound( BeamLoopSoundPath );
		UpdateBeamVisual();
	}

	private void ReleaseGrab( bool playReleaseSound = false )
	{
		bool wasGrabbing = _grabbedProp.IsValid();

		if ( _beamLoopSound.IsValid() )
		{
			_beamLoopSound.Stop( 0.1f );
			_beamLoopSound = null;
		}

		HideBeam();

		if ( wasGrabbing )
			_grabbedProp.IsGrabbed = false;

		_grabbedProp = null;
		_grabbedBody = null;
		_grabLocalNormal = Vector3.Up;
		_wasDragged = false;
		_throwVelocity = Vector3.Zero;

		if ( playReleaseSound && wasGrabbing )
			PlayLocalSound( BeamEndSoundPath );
	}

	private void HandleRightClick( Vector2 screenPos )
	{
		if ( !MenuCamera.IsValid() )
			return;

		var ray = MenuCamera.ScreenPixelToRay( screenPos );

		if ( _grabbedProp.IsValid() && _grabbedBody.IsValid() )
		{
			// Physgun-style punt of the currently held object.
			_grabbedBody.Sleeping = false;
			_grabbedBody.Velocity = ray.Forward * 1500f + Vector3.Up * 120f;
			_grabbedBody.AngularVelocity += Random.Shared.VectorInSphere( 8f );
			_grabbedProp.MarkDisturbed();
			ReleaseGrab( playReleaseSound: false );
			PlayLocalSound( GravPushSoundPath );
			return;
		}

		if ( TraceProp( screenPos, out var prop, out var body, out var tr ) )
		{
			var impulse = ray.Forward * (body.Mass.Clamp( 8f, 350f ) * 720f);
			body.Sleeping = false;
			body.ApplyImpulseAt( tr.HitPosition, impulse );
			prop.MarkDisturbed();
			MenuScene?.PulseAll( tr.HitPosition, 380f, 360f );
			PlayLocalSound( GravPushSoundPath );
			return;
		}

		// Empty air right-click sends a localized zero-G pulse wave through nearby props.
		MenuScene?.PulseAll( ray.Project( 750f ), 900f, 560f );
		PlayLocalSound( GravPushSoundPath );
	}

	private void ApplyAirBrush( Vector2 screenPos, Vector2 mouseDelta )
	{
		var ray = MenuCamera.ScreenPixelToRay( screenPos );
		var worldRight = MenuCamera.WorldRotation.Right;
		var worldUp = MenuCamera.WorldRotation.Up;
		var brushDir = (worldRight * mouseDelta.x - worldUp * mouseDelta.y).Normal;
		var brushSpeed = (mouseDelta.Length * 18f).Clamp( 40f, 550f );

		if ( MenuScene?.Props is not { Count: > 0 } props )
			return;

		foreach ( var prop in props )
		{
			if ( !prop.IsValid() || !prop.Body.IsValid() || prop.IsGrabbed )
				continue;

			var toProp = prop.WorldPosition - ray.Position;
			var along = Vector3.Dot( toProp, ray.Forward );
			if ( along < 120f || along > 2200f )
				continue;

			var closestPoint = ray.Position + ray.Forward * along;
			var distToRay = prop.WorldPosition.Distance( closestPoint );
			const float brushRadius = 320f;

			if ( distToRay > brushRadius )
				continue;

			var falloff = 1f - (distToRay / brushRadius);
			prop.Body.Sleeping = false;
			prop.Body.Velocity += brushDir * (brushSpeed * falloff * 0.25f);
			prop.Body.AngularVelocity += Random.Shared.VectorInSphere( 0.8f * falloff );
			prop.MarkDisturbed();
		}
	}

	private bool TraceProp( Vector2 screenPos, out MenuFloatingProp prop, out Rigidbody body, out SceneTraceResult result )
	{
		prop = null;
		body = null;
		result = default;

		if ( !MenuCamera.IsValid() )
			return false;

		var ray = MenuCamera.ScreenPixelToRay( screenPos );
		result = Scene.Trace.Ray( ray, 6500f )
			.WithTag( "menuprop" )
			.Run();

		if ( !result.Hit || !result.GameObject.IsValid() )
			return false;

		prop = result.GameObject.GetComponentInParent<MenuFloatingProp>();
		body = result.GameObject.GetComponentInParent<Rigidbody>();
		return prop.IsValid() && body.IsValid();
	}

	private bool TraceButton( Vector2 screenPos, out MenuWarehouseButton button, out SceneTraceResult result )
	{
		button = null;
		result = default;

		if ( !MenuCamera.IsValid() )
			return false;

		var ray = MenuCamera.ScreenPixelToRay( screenPos );
		result = Scene.Trace.Ray( ray, 6500f )
			.WithTag( "menubutton" )
			.HitTriggers()
			.Run();

		if ( !result.Hit || !result.GameObject.IsValid() )
			return false;

		button = result.GameObject.GetComponentInParent<MenuWarehouseButton>();
		return button.IsValid();
	}

	private void UpdateHover()
	{
		if ( _grabbedProp.IsValid() )
		{
			_hoveredButton = null;
			_hoveredProp = _grabbedProp;
			return;
		}

		if ( !_pointerInside )
		{
			ClearHover();
			return;
		}

		var hitButton = TraceButton( Mouse.Position, out var button, out var buttonTr );
		var hitProp = TraceProp( Mouse.Position, out var prop, out _, out var propTr );

		if ( hitButton && (!hitProp || buttonTr.Distance <= propTr.Distance + 40f) )
		{
			_hoveredButton = button;
			_hoveredProp = null;
		}
		else
		{
			_hoveredButton = null;
			_hoveredProp = hitProp ? prop : null;
		}
	}

	private void ClearHover()
	{
		_hoveredButton = null;
		_hoveredProp = null;
	}

	private void UpdateOutline()
	{
		if ( !_outline.IsValid() )
			return;

		var target = _grabbedProp.IsValid() ? _grabbedProp : _hoveredProp;
		if ( !target.IsValid() )
		{
			_outline.Enabled = false;
			_outline.Targets?.Clear();
			return;
		}

		var renderer = target.GetComponentInChildren<ModelRenderer>();
		if ( !renderer.IsValid() )
		{
			_outline.Enabled = false;
			_outline.Targets?.Clear();
			return;
		}

		_outline.Targets ??= [];
		_outline.Targets.Clear();
		_outline.Targets.Add( renderer );
		_outline.Width = 0.25f;
		_outline.Color = _grabbedProp.IsValid()
			? GamePreferences.PhysgunColorValue.WithAlpha( 1f )
			: new Color( 0.72f, 0.92f, 1f, 0.88f );
		_outline.Enabled = true;
	}

	private static SoundHandle PlayLocalSound( string path )
	{
		var handle = Sound.Play( path );
		if ( handle.IsValid() )
			handle.ListenLocal = true;

		return handle;
	}

	private void EnsureBeam()
	{
		if ( _beamObject.IsValid() && _beamRenderer.IsValid() )
			return;

		_beamObject = new GameObject( false, "MenuPhysgunBeam" )
		{
			Parent = GameObject
		};

		_beamRenderer = _beamObject.AddComponent<LineRenderer>();
		_beamRenderer.UseVectorPoints = true;
		_beamRenderer.VectorPoints = [Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero];
		_beamRenderer.Face = SceneLineObject.FaceMode.Camera;
		_beamRenderer.SplineInterpolation = 8;
		_beamRenderer.SplineTension = 0f;
		_beamRenderer.SplineContinuity = 0f;
		_beamRenderer.SplineBias = 0f;
		_beamRenderer.Opaque = true;
		_beamRenderer.Additive = false;
		_beamRenderer.Lighting = false;
		_beamRenderer.CastShadows = false;
		_beamRenderer.Texturing = TrailTextureConfig.Default with
		{
			Material = Material.Load( BeamMaterialPath ),
			WorldSpace = true,
			UnitsPerTexture = 2048f,
			Scale = 1f,
			Offset = 0f,
			Scroll = -1f
		};

		var width = new Curve(
			new Curve.Frame( 0f, 0f ),
			new Curve.Frame( 0.35f, 0.9f ),
			new Curve.Frame( 0.85f, 1f ),
			new Curve.Frame( 1f, 0.55f )
		);
		width.ValueRange = new Vector2( 2.2f, 5.5f );
		_beamRenderer.Width = width;

		_appliedBeamColor = null;
		ApplyBeamColor( GamePreferences.PhysgunColorValue );
	}

	private void ApplyBeamColor( Color beamColor )
	{
		if ( !_beamRenderer.IsValid() || _appliedBeamColor == beamColor )
			return;

		_appliedBeamColor = beamColor;
		var startColor = Physgun.Tint( new Color( 1.93488f, 3.51814f, 4f, 1f ), beamColor );
		var endColor = Physgun.Tint( new Color( 1.93f, 3.52f, 4f, 1f ), beamColor );
		_beamRenderer.Color = new Gradient(
			new Gradient.ColorFrame( 0f, startColor ),
			new Gradient.ColorFrame( 1f, endColor )
		);
	}

	private void UpdateBeamVisual()
	{
		if ( !_stageActive || !_grabbedProp.IsValid() || !_grabbedBody.IsValid() || !MenuCamera.IsValid() || (MenuScene.IsValid() && !MenuScene.IsSceneReady) )
		{
			HideBeam();
			return;
		}

		EnsureBeam();

		var beamColor = GamePreferences.PhysgunColorValue;
		ApplyBeamColor( beamColor );

		var originRay = MenuCamera.ScreenNormalToRay( new Vector2( 0.5f, 1.03f ) );
		var startPos = originRay.Project( 28f );

		var endPos = _grabbedBody.WorldTransform.PointToWorld( _grabLocalOffset );
		var endNormal = _grabbedBody.WorldTransform.NormalToWorld( _grabLocalNormal );
		if ( endNormal.IsNearZeroLength )
			endNormal = (startPos - endPos).Normal;
		else
			endNormal = endNormal.Normal;

		var aimTarget = MenuCamera.ScreenPixelToRay( Mouse.Position ).Project( _grabDistance );
		var aimDir = aimTarget.DistanceSquared( startPos ) > 0.001f
			? (aimTarget - startPos).Normal
			: MenuCamera.WorldRotation.Forward;

		var distance = startPos.Distance( endPos );
		var targetMid = startPos + aimDir * (distance * 0.33f) + Noise.FbmVector( 2, Time.Now * 400f, Time.Now * 100f ) * 1.5f;

		bool justEnabled = !_beamObject.Enabled;
		const float beamFrequency = 128f;
		const float beamDamping = 0.8f;
		const float beamMaxSwayDeg = 5f;

		if ( !justEnabled )
		{
			if ( _prevBeamDistance > 1f && distance / _prevBeamDistance < 0.5f )
			{
				_beamMidSpring = new Vector3.SpringDamped( targetMid, targetMid, beamFrequency, beamDamping );
			}

			var alongFwd = Vector3.Dot( _beamMidSpring.Current - startPos, aimDir );
			if ( alongFwd < 0f )
			{
				var clamped = _beamMidSpring.Current - aimDir * alongFwd;
				_beamMidSpring = new Vector3.SpringDamped( clamped, targetMid, beamFrequency, beamDamping );
			}
		}

		_prevBeamDistance = distance;

		_beamMidSpring.Target = targetMid;
		_beamMidSpring.Frequency = beamFrequency;
		_beamMidSpring.Damping = beamDamping;
		_beamMidSpring.Update( Time.Delta );

		var restMid = startPos + aimDir * (distance * 0.33f);
		var maxSway = distance * 0.33f * MathF.Tan( beamMaxSwayDeg.DegreeToRadian() );
		var sway = _beamMidSpring.Current - restMid;
		if ( sway.Length > maxSway )
		{
			_beamMidSpring.Current = restMid + sway.Normal * maxSway;
		}

		if ( _beamRenderer.VectorPoints == null || _beamRenderer.VectorPoints.Count != 4 )
			_beamRenderer.VectorPoints = [Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero];

		_beamRenderer.VectorPoints[0] = startPos;
		_beamRenderer.VectorPoints[1] = justEnabled ? targetMid : _beamMidSpring.Current;

		var endHook = endPos + endNormal * 12f;
		_beamRenderer.VectorPoints[2] = Vector3.Lerp( endHook, _beamRenderer.VectorPoints[1], 0.3f + MathF.Sin( Time.Now * 10f ) * 0.2f );
		_beamRenderer.VectorPoints[3] = endPos;

		if ( justEnabled )
		{
			_beamObject.Enabled = true;
			_beamMidSpring = new Vector3.SpringDamped( targetMid, targetMid, beamFrequency, beamDamping );
		}

		var endTx = new Transform( endPos, Rotation.LookAt( endNormal ) );
		if ( !_grabEffect.IsValid() && ResourceLibrary.Get<PrefabFile>( GrabEffectPrefabPath ) is { } grabPrefab )
		{
			_grabEffect = GameObject.Clone( grabPrefab, new CloneConfig { Transform = endTx, StartEnabled = true } );
			if ( _grabEffect.IsValid() )
			{
				PhysgunEffectColor.Apply( _grabEffect, beamColor );
				if ( _grabEffect.GetComponent<PhysgunGrabSpark>()?.Spark is { } spark )
				{
					var sparkObj = GameObject.Clone( spark, new CloneConfig { Transform = endTx, StartEnabled = true } );
					if ( sparkObj.IsValid() )
						PhysgunEffectColor.Apply( sparkObj, beamColor );
				}
			}
		}

		if ( _grabEffect.IsValid() )
		{
			_grabEffect.WorldTransform = endTx;
		}
	}

	private void HideBeam()
	{
		if ( _beamObject.IsValid() )
			_beamObject.Enabled = false;

		if ( _grabEffect.IsValid() )
		{
			_grabEffect.Destroy();
			_grabEffect = null;
		}
	}
}
