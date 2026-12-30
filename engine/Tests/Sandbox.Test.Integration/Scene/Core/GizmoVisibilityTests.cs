using System;

namespace SceneTests;

[TestClass, DoNotParallelize]
public class GizmoVisibilityTests
{
	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	sealed class View : IDisposable
	{
		readonly Sandbox.Internal.TypeLibrary _library = Game.TypeLibrary;
		internal readonly Scene Scene;
		internal readonly Gizmo.Instance Gizmo = new();
		internal readonly SceneCamera Camera = new()
		{
			Position = new Vector3( -1000, 0, 0 ),
			Rotation = Rotation.Identity,
			Ortho = true,
			OrthoHeight = 512,
			Size = 512,
			ZNear = 1,
			ZFar = 4096
		};

		internal View()
		{
			Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
			Scene = new Scene( true, false );
		}

		internal Gizmo.Inputs Input( bool down = false, float y = 0 ) => new()
		{
			Camera = Camera,
			IsHovered = true,
			LeftMouse = down,
			CursorPosition = new Vector2( y, 0 ),
			CursorRay = new Ray( new Vector3( -1000, y, 0 ), Vector3.Forward )
		};

		internal void Frame( GameObject reported = null, float y = 0 )
		{
			Gizmo.Input = Input( y: y );
			using var scene = Scene.PushScope();
			using var gizmo = Gizmo.PushScope();
			if ( reported is not null )
			{
				using var scope = Sandbox.Gizmo.ObjectScope( reported, reported.WorldTransform );
				Sandbox.Gizmo.Hitbox.TrySetHovered( 1000 );
			}
			GizmoBenchmarkProbe.Calls = 0;
			Scene.DrawGizmos();
		}

		public void Dispose()
		{
			Gizmo.Dispose();
			Camera.Dispose();
			Scene.Destroy();
			Game.TypeLibrary = _library;
		}
	}

	[TestMethod]
	public void DisabledGizmosSkipCallbacksButKeepSceneSelection()
	{
		using var view = new View();
		var target = view.Scene.CreateObject();
		target.Components.Create<GizmoBenchmarkProbe>();
		view.Frame();
		view.Gizmo.Settings.GizmosEnabled = false;
		view.Frame();
		Assert.AreEqual( 0, GizmoBenchmarkProbe.Calls );
		Assert.AreEqual( 0, view.Gizmo.hitShapes.Count );
		Assert.AreEqual( 0, view.Gizmo.World.SceneObjects.Count( x => x.RenderingEnabled ) );
		view.Gizmo.QueuePointerEvent( view.Input( true ) );
		view.Gizmo.QueuePointerEvent( view.Input( false ) );
		view.Frame( target );
		Assert.IsTrue( view.Gizmo.Selection.Contains( target ) );
		Assert.AreEqual( 0, GizmoBenchmarkProbe.Calls );
	}

	[TestMethod]
	[DataRow( "object" )]
	[DataRow( "component" )]
	[DataRow( "type" )]
	[DataRow( "disabled" )]
	[DataRow( "inactive" )]
	public void HiddenGizmosDoNotPickPreviousGeometry( string hide )
	{
		using var view = new View();
		var target = view.Scene.CreateObject();
		var probe = target.Components.Create<GizmoBenchmarkProbe>();
		view.Frame();
		view.Frame();
		Assert.AreSame( target, view.Gizmo.current.HoveredObject );
		switch ( hide )
		{
			case "object": target.Flags |= GameObjectFlags.Hidden; break;
			case "component": probe.Flags |= ComponentFlags.Hidden; break;
			case "type": view.Gizmo.Settings.SetGizmoEnabled( probe.GetType(), false ); break;
			case "disabled": view.Gizmo.Settings.GizmosEnabled = false; break;
			case "inactive": probe.Enabled = false; break;
		}
		view.Frame();
		Assert.IsNull( view.Gizmo.current.HoveredObject );
		Assert.AreEqual( 0, GizmoBenchmarkProbe.Calls );
		Assert.AreEqual( 0, view.Gizmo.World.SceneObjects.Count( x => x.RenderingEnabled ) );
	}

	[TestMethod]
	public void StationaryPickingReusesResultsAndInvalidatesForInputViewAndGeometry()
	{
		using var view = new View();
		var target = view.Scene.CreateObject();
		target.Components.Create<GizmoBenchmarkProbe>();
		view.Frame();
		view.Frame();
		var traces = view.Gizmo.PickTraceCount;
		view.Frame();
		Assert.AreEqual( traces, view.Gizmo.PickTraceCount );
		Assert.AreSame( target, view.Gizmo.current.HoveredObject );
		view.Frame( y: 100 );
		Assert.IsTrue( view.Gizmo.PickTraceCount > traces );
		Assert.IsNull( view.Gizmo.current.HoveredObject );
		traces = view.Gizmo.PickTraceCount;
		view.Camera.OrthoHeight *= 2;
		view.Frame( y: 100 );
		Assert.IsTrue( view.Gizmo.PickTraceCount > traces );
		target.WorldPosition = Vector3.Left * 100;
		view.Frame( y: 100 );
		view.Frame( y: 100 );
		Assert.AreSame( target, view.Gizmo.current.HoveredObject );
	}

	[EditorHandle( Icon = "lightbulb" )]
	public sealed class IconHandleProbe : Component
	{
	}

	// Issue 11779's own example: the icon is called lightbulb, so this isn't shaped to a single glyph
	[EditorHandle( Icon = "light_bulb" )]
	public sealed class WideIconHandleProbe : Component
	{
	}

	// Only the first frame test uses this text, so nothing has cached it before that test's first frame
	[EditorHandle( Icon = "first_light_bulb" )]
	public sealed class UncachedIconHandleProbe : Component
	{
	}

	/// <summary>The cached text a probe's handle draws, for where the text is inside its texture.</summary>
	static TextRendering.TextBlock IconText( string icon )
	{
		var text = new TextRendering.Scope( icon, Color.White, 64, "Material Symbols Outlined", 400 );
		text.Shadow = new TextRendering.Shadow { Enabled = true, Color = Color.Black, Offset = 2, Size = 8 };
		text.ShadowUnder = new TextRendering.Shadow { Enabled = true, Color = Color.Transparent, Offset = -2, Size = 8 };
		return TextRendering.GetOrCreateTextBlock( text, TextFlag.Center );
	}

	static Gizmo.Inputs CursorAt( View view, Vector2 cursor, bool down = false ) => view.Input( down ) with
	{
		CursorPosition = cursor,
		CursorRay = new Ray( new Vector3( -1000, cursor.x, cursor.y ), Vector3.Forward )
	};

	/// <summary>A frame of a scene with a single icon handle: the size of its sprite, and the texture on it.</summary>
	static (Vector2 Size, Texture Texture) DrawIcon( View view, Vector2 cursor = default )
	{
		view.Gizmo.Input = CursorAt( view, cursor );
		using var scene = view.Scene.PushScope();
		using var gizmo = view.Gizmo.PushScope();
		view.Scene.DrawGizmos();

		// Read before the frame ends, which hands the vertices over and clears them
		var sprite = view.Gizmo.World.SceneObjects.OfType<VertexSceneObject>().Single();
		var size = sprite.Vertices.Single().TexCoord0;
		return (new Vector2( size.x, size.y ), sprite.State.Texture);
	}

	/// <summary>
	/// An [EditorHandle] icon is drawn in the proportions of its text, and its shadow's padding doesn't shrink it inside the
	/// handle's hitbox (issue 11779).
	/// </summary>
	[TestMethod]
	public void IconHandlesKeepTheirShapeAndFillTheirHitbox()
	{
		AssertIcon<IconHandleProbe>( "lightbulb" );
		AssertIcon<WideIconHandleProbe>( "light_bulb" );

		static void AssertIcon<T>( string icon ) where T : Component, new()
		{
			using var view = new View();
			view.Scene.CreateObject().Components.Create<T>();
			var sprite = DrawIcon( view ).Size;
			var hitbox = new Vector2( view.Gizmo.hitShapes.Single().B );
			var measured = IconText( icon ).Size;

			Assert.AreEqual( sprite.x / measured.x, sprite.y / measured.y, 0.001f, $"{icon} is stretched: {measured} drawn as {sprite}" );
			Assert.IsTrue( sprite.y > hitbox.y, $"{icon} with its shadow's padding is drawn {sprite.y} high, squeezed into its {hitbox.y} hitbox" );
		}
	}

	/// <summary>
	/// An icon can be hovered and clicked anywhere on its visible text, and not beyond it, even when it's wider than the
	/// handle (issue 11779).
	/// </summary>
	[TestMethod]
	public void WideIconHandlesAreClickableAcrossTheirVisibleText()
	{
		foreach ( var worldSpace in new[] { false, true } )
		{
			AssertClickable<IconHandleProbe>( "lightbulb", worldSpace, hovered: false );
			AssertClickable<WideIconHandleProbe>( "light_bulb", worldSpace, hovered: false );
		}
	}

	/// <summary>
	/// Hovering an icon enlarges it, and the enlarged text can be clicked right to its edges too (issue 11779).
	/// </summary>
	[TestMethod]
	public void HoveredIconHandlesAreClickableAcrossTheirEnlargedText()
	{
		foreach ( var worldSpace in new[] { false, true } )
		{
			AssertClickable<IconHandleProbe>( "lightbulb", worldSpace, hovered: true );
			AssertClickable<WideIconHandleProbe>( "light_bulb", worldSpace, hovered: true );
		}
	}

	/// <summary>
	/// The first frame to draw a wide icon, before its text is cached, already records a hitbox as wide as the text (issue 11779).
	/// </summary>
	[TestMethod]
	public void UncachedWideIconHandlesAreClickableFromTheirFirstFrame()
	{
		using var view = new View();
		view.Gizmo.Settings.WorldSpaceGizmos = false;
		var target = view.Scene.CreateObject();
		target.Components.Create<UncachedIconHandleProbe>();

		// Measuring the text would cache it, so that has to wait until the handle has drawn it
		var sprite = DrawIcon( view, new Vector2( 1000, 0 ) ).Size;
		var hitbox = new Vector2( view.Gizmo.hitShapes.Single().B );
		var block = IconText( "first_light_bulb" );
		var width = block.Layout.MeasuredWidth * sprite.y / block.Size.y;
		Assert.IsTrue( width > 40, $"The text is only {width} wide, it would fit in a handle's default hitbox" );
		Assert.IsTrue( hitbox.x >= width - 0.01f, $"The first hitbox is {hitbox.x} wide, its text is {width}" );

		// A frame picks from the hitboxes of the one before it, so this hovers the one the first frame recorded
		DrawIcon( view, new Vector2( width * 0.5f - 1, 0 ) );
		Assert.AreSame( target, view.Gizmo.current.HoveredObject, "The text's edge can't be hovered from the first frame's hitbox" );
	}

	/// <summary>
	/// Move the cursor from its resting place, on the icon or far away from it, to each edge of the text in the sprite that was
	/// drawn while it rested there.
	/// </summary>
	static void AssertClickable<T>( string icon, bool worldSpace, bool hovered ) where T : Component, new()
	{
		using var view = new View();
		view.Gizmo.Settings.WorldSpaceGizmos = worldSpace;
		var target = view.Scene.CreateObject();
		target.Components.Create<T>();
		var state = $"{icon}, hovered {hovered}, world space {worldSpace}";

		// Nothing can be hovered until a frame has added its hitbox
		var rest = hovered ? Vector2.Zero : new Vector2( 1000, 0 );
		var first = DrawIcon( view, rest );
		var sprite = DrawIcon( view, rest );
		Assert.AreSame( hovered ? target : null, view.Gizmo.current.HoveredObject, $"Not at rest: {state}" );
		if ( hovered ) Assert.IsTrue( sprite.Size.y > first.Size.y, $"Hovering didn't enlarge the icon: {state}" );

		var block = IconText( icon );
		var scale = sprite.Size.y / block.Size.y;
		Assert.AreEqual( scale, sprite.Size.x / block.Size.x, 0.001f, $"Stretched, {block.Size} drawn as {sprite.Size}: {state}" );
		Assert.AreSame( block.Texture ?? Texture.Invalid, sprite.Texture, $"The handle drew other text than the test measures: {state}" );

		// Where the text is in the texture, in texture pixels
		var layout = block.Layout;
		var overhang = layout.MeasuredOverhang;
		var x = block.BlockOrigin.x + layout.MeasuredPadding.Left;
		var y = block.BlockOrigin.y;
		var min = new Vector2( x - overhang.Left, y - overhang.Top );
		var max = new Vector2( x + layout.MeasuredWidth + overhang.Right, y + layout.MeasuredHeight + overhang.Bottom );
		var middle = (min + max) * 0.5f;

		// The camera shows a world unit per pixel, so both modes are measured in the same units. It looks along +x: right is -y.
		Vector2 Cursor( Vector2 pixel ) => (block.Size * 0.5f - pixel) * scale;

		foreach ( var (edge, outwards) in new[]
		{
			(new Vector2( min.x, middle.y ), new Vector2( -1, 0 )),
			(new Vector2( max.x, middle.y ), new Vector2( 1, 0 )),
			(new Vector2( middle.x, min.y ), new Vector2( 0, -1 )),
			(new Vector2( middle.x, max.y ), new Vector2( 0, 1 ))
		} )
		{
			var inside = Cursor( edge - outwards );
			DrawIcon( view, rest );
			DrawIcon( view, inside );
			Assert.AreSame( target, view.Gizmo.current.HoveredObject, $"The text's {outwards} edge can't be hovered: {state}" );

			// The texture's size is in whole pixels, so its text can have up to two to spare
			var outside = Cursor( edge + outwards * 3 );
			DrawIcon( view, rest );
			DrawIcon( view, outside );
			Assert.IsNull( view.Gizmo.current.HoveredObject, $"Hovered past the text's {outwards} edge: {state}" );
		}

		var click = Cursor( new Vector2( min.x + 1, middle.y ) );
		DrawIcon( view, rest );
		view.Gizmo.QueuePointerEvent( CursorAt( view, click, down: true ) );
		view.Gizmo.QueuePointerEvent( CursorAt( view, click ) );
		DrawIcon( view, click );
		Assert.IsTrue( view.Gizmo.Selection.Contains( target ), $"Clicking the edge of the text didn't select its object: {state}" );
	}

	[TestMethod]
	public void CachedComponentsRefreshAfterAdditionRemovalAndTypeToggle()
	{
		using var view = new View();
		var target = view.Scene.CreateObject();
		view.Frame();
		var probe = target.Components.Create<GizmoBenchmarkProbe>();
		view.Frame();
		Assert.AreEqual( 1, GizmoBenchmarkProbe.Calls );
		probe.Destroy();
		view.Frame();
		Assert.AreEqual( 0, GizmoBenchmarkProbe.Calls );
		target.Components.Create<GizmoBenchmarkProbe>();
		view.Gizmo.Settings.SetGizmoEnabled( typeof( GizmoBenchmarkProbe ), false );
		view.Frame();
		Assert.AreEqual( 0, GizmoBenchmarkProbe.Calls );
		view.Gizmo.Settings.SetGizmoEnabled( typeof( GizmoBenchmarkProbe ), true );
		view.Frame();
		Assert.AreEqual( 1, GizmoBenchmarkProbe.Calls );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	[DataRow( false )]
	[DataRow( true )]
	public void ShortVisibilityChangesReusePathsAndBuffers( bool toggleType )
	{
		using var view = new View();
		for ( var i = 0; i < 100; ++i ) view.Scene.CreateObject().Components.Create<GizmoBenchmarkProbe>();
		view.Frame();
		var original = view.Gizmo.World.SceneObjects.Single();
		Allocations.AssertSettles( "hide/show without rebuilding scopes or GPU batches", () =>
		{
			if ( toggleType ) view.Gizmo.Settings.SetGizmoEnabled( typeof( GizmoBenchmarkProbe ), false );
			else view.Gizmo.Settings.GizmosEnabled = false;
			view.Frame();
			if ( toggleType ) view.Gizmo.Settings.SetGizmoEnabled( typeof( GizmoBenchmarkProbe ), true );
			else view.Gizmo.Settings.GizmosEnabled = true;
			view.Frame();
		} );
		Assert.AreSame( original, view.Gizmo.World.SceneObjects.Single() );
		Assert.IsTrue( original.RenderingEnabled );
	}
}
