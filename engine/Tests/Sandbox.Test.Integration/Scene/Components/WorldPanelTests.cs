using Sandbox.VR;

namespace SceneTests.Components;

[TestClass]
public class WorldPanelComponentTest
{
	/// <summary>
	/// Enabling the WorldPanel component creates a world-space root panel
	/// (Sandbox.UI.WorldPanel) at the GameObject's transform, marked as a world
	/// panel that renders manually, with the default interaction range and the
	/// world panel's default 2x panel scale.
	/// </summary>
	[TestMethod]
	public void EnableCreatesWorldSpacePanel()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 100, 200, 300 );

		var wp = go.Components.Create<WorldPanel>();
		var panel = wp.GetPanel() as Sandbox.UI.WorldPanel;

		Assert.IsNotNull( panel, "GetPanel should return the world space root panel" );
		Assert.IsTrue( panel.IsWorldPanel );
		Assert.IsTrue( panel.RenderedManually );
		Assert.AreEqual( go, panel.GameObject );
		Assert.IsTrue( panel.Position.Distance( go.WorldPosition ) < 0.001f );
		Assert.AreEqual( 1000.0f, panel.MaxInteractionDistance );
		Assert.AreEqual( 2.0f, panel.Scale );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The world panel's transform is re-copied from the GameObject during the
	/// pre-render stage, so moving and rotating the GameObject moves the panel
	/// after a tick.
	/// </summary>
	[TestMethod]
	public void TransformFollowsGameObjectAfterTick()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		go.WorldPosition = new Vector3( 50, -20, 10 );
		go.WorldRotation = Rotation.From( 0, 90, 0 );

		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		Assert.IsTrue( panel.Position.Distance( go.WorldPosition ) < 0.001f, "Panel should follow the GameObject position" );
		Assert.IsTrue( Vector3.Dot( panel.Rotation.Forward, go.WorldRotation.Forward ) > 0.999f, "Panel should follow the GameObject rotation" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// PanelSize and the alignment properties drive the panel bounds: the default
	/// Center/Center alignment centers the rect around the origin, while Left/Top
	/// anchors it at the origin.
	/// </summary>
	[TestMethod]
	public void PanelSizeAndAlignmentDriveBounds()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		Assert.AreEqual( new Vector2( 512 ), wp.PanelSize );

		scene.GameTick();

		var b = panel.PanelBounds;
		Assert.AreEqual( -256f, b.Left );
		Assert.AreEqual( -256f, b.Top );
		Assert.AreEqual( 512f, b.Width );
		Assert.AreEqual( 512f, b.Height );

		wp.HorizontalAlign = WorldPanel.HAlignment.Left;
		wp.VerticalAlign = WorldPanel.VAlignment.Top;
		scene.GameTick();

		b = panel.PanelBounds;
		Assert.AreEqual( 0f, b.Left );
		Assert.AreEqual( 0f, b.Top );
		Assert.AreEqual( 512f, b.Width );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// RenderScale scales the world transform of the panel up while dividing the
	/// panel bounds down, so the panel renders larger without changing its layout
	/// resolution.
	/// </summary>
	[TestMethod]
	public void RenderScaleScalesTransformAndBounds()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		wp.RenderScale = 2.0f;
		scene.GameTick();

		Assert.AreEqual( 2.0f, panel.WorldScale, 0.001f );

		var b = panel.PanelBounds;
		Assert.AreEqual( -128f, b.Left );
		Assert.AreEqual( -128f, b.Top );
		Assert.AreEqual( 256f, b.Width );
		Assert.AreEqual( 256f, b.Height );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// With Billboard set the panel aligns to the main camera's view plane.
	/// </summary>
	[TestMethod]
	public void BillboardFacesCameraPlane()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camGo = scene.CreateObject();
		camGo.WorldPosition = new Vector3( 500, 200, 100 );
		camGo.WorldRotation = Rotation.From( 30, 160, 0 );
		camGo.Components.Create<CameraComponent>();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		wp.Billboard = TextRenderer.BillboardMode.Always;
		scene.GameTick();

		Assert.IsTrue( Vector3.Dot( panel.Rotation.Forward, camGo.WorldRotation.Backward ) > 0.99f, "Panel should face back along the camera's view" );

		go.Destroy();
		camGo.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// InteractionRange writes straight through to the live world panel's
	/// MaxInteractionDistance while the component is enabled.
	/// </summary>
	[TestMethod]
	public void InteractionRangePropagatesLive()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		Assert.AreEqual( 1000.0f, wp.InteractionRange );
		Assert.AreEqual( 1000.0f, panel.MaxInteractionDistance );

		wp.InteractionRange = 250.0f;
		Assert.AreEqual( 250.0f, panel.MaxInteractionDistance, "Setter should update the live panel" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// GameObject tags are copied onto the world panel's scene object at enable,
	/// and tag changes made afterwards propagate through OnTagsChanged.
	/// </summary>
	[TestMethod]
	public void TagsPropagateToSceneObject()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.Tags.Add( "hud" );

		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		Assert.IsTrue( panel.Tags.Has( "hud" ), "Tags present at enable should be copied" );

		go.Tags.Add( "extra" );
		scene.GameTick();

		Assert.IsTrue( panel.Tags.Has( "extra" ), "Tag changes should propagate to the world panel" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Disabling the component deletes the world panel immediately and nulls
	/// GetPanel. Re-enabling creates a brand new world panel instance.
	/// </summary>
	[TestMethod]
	public void DisableTearsDownPanel()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		Assert.IsTrue( panel.IsValid );

		wp.Enabled = false;

		Assert.IsNull( wp.GetPanel(), "Disable should null the world panel" );
		Assert.IsFalse( panel.IsValid, "Disable should delete the world panel immediately" );

		wp.Enabled = true;

		var second = wp.GetPanel();
		Assert.IsNotNull( second );
		Assert.AreNotSame( panel, second, "Re-enable should create a new world panel" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// WorldPanel properties survive a serialize / deserialize round trip of the
	/// owning GameObject.
	/// </summary>
	[TestMethod]
	public void SerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wp = go.Components.Create<WorldPanel>();
		wp.PanelSize = new Vector2( 256, 128 );
		wp.RenderScale = 0.5f;
		wp.Billboard = TextRenderer.BillboardMode.YOnly;
		wp.HorizontalAlign = WorldPanel.HAlignment.Left;
		wp.VerticalAlign = WorldPanel.VAlignment.Bottom;
		wp.InteractionRange = 123.0f;

		var json = go.Serialize().ToJsonString();
		var jsonObject = Json.ParseToJsonObject( json );
		Assert.IsNotNull( jsonObject );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var copy = new GameObject( false );
		copy.Deserialize( jsonObject );
		copy.Enabled = true;

		var wp2 = copy.GetComponent<WorldPanel>();
		Assert.IsNotNull( wp2 );
		Assert.AreEqual( new Vector2( 256, 128 ), wp2.PanelSize );
		Assert.AreEqual( 0.5f, wp2.RenderScale );
		Assert.AreEqual( TextRenderer.BillboardMode.YOnly, wp2.Billboard );
		Assert.AreEqual( WorldPanel.HAlignment.Left, wp2.HorizontalAlign );
		Assert.AreEqual( WorldPanel.VAlignment.Bottom, wp2.VerticalAlign );
		Assert.AreEqual( 123.0f, wp2.InteractionRange );

		go.Destroy();
		copy.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// With Left/Top alignment the cull bounds must contain all four exact corners of
	/// the panel as the renderer places them. Corners come from the panel's own
	/// WorldMat (the matrix handed to the UI shader). Panel pixels are y-down and the
	/// world panel shader draws them into the y-up object frame, so pixel (x, y) is drawn
	/// at WorldMat * (x, -y, 0). TextRenderer.CalculateBounds relies on the same flip.
	/// The panel's own hit test is checked against the same points, so drawing, input
	/// and culling all agree. On master the bounds are mirrored onto the Right side of
	/// the anchor, so the far corners fall outside them and the panel is culled.
	/// </summary>
	[TestMethod]
	public void LeftTopAlignedCullBoundsCoverDrawnArea()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 100, 200, 300 );
		go.WorldRotation = Rotation.From( 20, 30, 0 );
		go.WorldScale = 2;

		var wp = go.Components.Create<WorldPanel>();
		var panel = (Sandbox.UI.WorldPanel)wp.GetPanel();

		wp.HorizontalAlign = WorldPanel.HAlignment.Left;
		wp.VerticalAlign = WorldPanel.VAlignment.Top;
		scene.GameTick();
		panel.PreLayout( default );
		panel.Layout();

		var rect = panel.PanelBounds;
		Assert.AreEqual( Vector2.Zero, rect.TopLeft, "Left/Top alignment should anchor the panel at its top-left corner" );
		Assert.IsTrue( rect.Width > 0 && rect.Height > 0, $"Panel should have an area, got {rect}" );

		var worldMat = panel.WorldMatrix;
		Assert.IsTrue( worldMat.HasValue, "World panel should supply a render matrix" );

		// Where the renderer draws a panel pixel
		Vector3 Drawn( Vector2 px ) => worldMat.Value.Transform( new Vector3( px.x, -px.y, 0 ) );

		var rotation = panel.Rotation;
		bool HitTest( Vector3 world, out Vector2 local )
		{
			var ray = new Ray( world + rotation.Forward * 50, rotation.Backward );
			return panel.RayToLocalPosition( ray, out local, out _ );
		}

		var corners = new[] { rect.TopLeft, rect.TopRight, rect.BottomLeft, rect.BottomRight };
		var bounds = panel.SceneObject.Bounds;

		foreach ( var px in corners )
		{
			var world = Drawn( px );
			Assert.IsTrue( bounds.Contains( world, 0.01f ), $"Cull bounds {bounds} should contain drawn panel corner {world} (pixel {px})" );

			// Input agrees with the renderer: a point just inside this corner hits that pixel
			var inside = px + (rect.Center - px).Normal * 2;
			Assert.IsTrue( HitTest( Drawn( inside ), out var local ), $"Panel should be hit at drawn pixel {inside}" );
			Assert.IsTrue( local.Distance( inside ) < 0.1f, $"Drawn pixel {inside} hit tested as {local}" );
		}

		// Bounds should be tight around the drawn panel, not padded out to cover both sides of the anchor.
		// Scene objects keep their bounds snapped outward to whole units, so allow at most one unit of slack.
		var drawnBox = BBox.FromPoints( corners.Select( Drawn ) );
		for ( int axis = 0; axis < 3; axis++ )
		{
			Assert.IsTrue( bounds.Mins[axis] <= drawnBox.Mins[axis] + 0.01f && bounds.Mins[axis] > drawnBox.Mins[axis] - 1.01f
				&& bounds.Maxs[axis] >= drawnBox.Maxs[axis] - 0.01f && bounds.Maxs[axis] < drawnBox.Maxs[axis] + 1.01f,
				$"Cull bounds {bounds} should match the drawn panel extents {drawnBox} on axis {axis}" );
		}

		go.Destroy();
		scene.ProcessDeletes();
	}
}

[TestClass]
public class WorldInputComponentTest
{
	/// <summary>
	/// WorldInput exposes sensible defaults: Attack1/Attack2 as the click actions,
	/// the left VR hand as input source, no hovered panel, and a live
	/// WorldPanelInput state object.
	/// </summary>
	[TestMethod]
	public void DefaultPropertySurface()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wi = go.Components.Create<WorldInput>();

		Assert.AreEqual( "Attack1", wi.LeftMouseAction );
		Assert.AreEqual( "Attack2", wi.RightMouseAction );
		Assert.AreEqual( VRHand.HandSources.Left, wi.VRHandSource );
		Assert.IsNull( wi.Hovered );
		Assert.IsNotNull( wi.WorldPanelInput );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Every update the component aims its WorldPanelInput ray from the GameObject
	/// position along its forward direction (no camera exists in this scene, so
	/// the mouse-cursor override path can't kick in).
	/// </summary>
	[TestMethod]
	public void UpdateAssignsRayFromTransform()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 10, 20, 30 );
		go.WorldRotation = Rotation.From( 10, 45, 0 );

		var wi = go.Components.Create<WorldInput>();

		scene.GameTick();

		var ray = wi.WorldPanelInput.Ray;
		Assert.IsTrue( ray.Position.Distance( go.WorldPosition ) < 0.001f, "Ray should start at the GameObject position" );
		Assert.IsTrue( Vector3.Dot( ray.Forward, go.WorldRotation.Forward ) > 0.999f, "Ray should point along the GameObject forward" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// WorldInput properties survive a serialize / deserialize round trip of the
	/// owning GameObject.
	/// </summary>
	[TestMethod]
	public void SerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var wi = go.Components.Create<WorldInput>();
		wi.LeftMouseAction = "Use";
		wi.RightMouseAction = "Menu";
		wi.VRHandSource = VRHand.HandSources.Right;

		var json = go.Serialize().ToJsonString();
		var jsonObject = Json.ParseToJsonObject( json );
		Assert.IsNotNull( jsonObject );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var copy = new GameObject( false );
		copy.Deserialize( jsonObject );
		copy.Enabled = true;

		var wi2 = copy.GetComponent<WorldInput>();
		Assert.IsNotNull( wi2 );
		Assert.AreEqual( "Use", wi2.LeftMouseAction );
		Assert.AreEqual( "Menu", wi2.RightMouseAction );
		Assert.AreEqual( VRHand.HandSources.Right, wi2.VRHandSource );

		go.Destroy();
		copy.Destroy();
		scene.ProcessDeletes();
	}
}
