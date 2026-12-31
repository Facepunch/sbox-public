using Sandbox.Engine.Settings;
using Sandbox.Rendering;
using Sandbox.UI;
using System;

namespace Editor;

public partial class SceneRenderingWidget
{
	// Renders like a window does, into a texture alone
	BorealisVulkanWindow borealis;

	// Nothing has been rendered into the texture since it was made
	bool targetIsNew;

	// The size in units and scale the panel was last laid out for
	(Vector2 Size, float Scale) laidOutFor;
	Vector2 laidOutPixels;

	/// <summary>
	/// The size it renders at.
	/// </summary>
	internal Vector2 PixelSize
	{
		get
		{
			var scale = DpiScale;
			if ( laidOutFor == (Size, scale) && laidOutPixels.x >= 1 && laidOutPixels.y >= 1 ) return laidOutPixels;
			return new Vector2( MathF.Floor( Size.x * scale ), MathF.Floor( Size.y * scale ) );
		}
	}

	private protected override WidgetPanel CreatePanel() => new SceneViewPanel( this );

	/// <summary>
	/// Its window is about to be laid out, so it's on screen. The texture is made the size it's about to be drawn at.
	/// </summary>
	internal void OnPanelTick( SceneViewPanel panel )
	{
		// A window that's drawn outside the editor's frame, as one being resized is, stretches what it has
		if ( !inOutput || renderingStopped || !Visible || HostWindow is not { } window ) return;
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return;

		// What layout made of the size wins over what we expect it to
		var sized = (Size, DpiScale);
		laidOutPixels = laidOutFor == sized ? panel.Box.Rect.Size : default;
		laidOutFor = sized;

		borealis ??= new BorealisVulkanWindow( backend );
		borealis.Samples = SampleCount();

		var before = borealis.Target;
		if ( !borealis.Update( PixelSize ) ) return;

		if ( borealis.Target != before )
		{
			targetIsNew = true;
			panel.Repaint();
		}

		shownIn = window;
		if ( !shown.Contains( this ) ) shown.Add( this );
	}

	/// <summary>
	/// Draw what was rendered, a pixel to a pixel. There's nothing until the first frame has been.
	/// </summary>
	internal void DrawTarget( Painter painter, Rect rect )
	{
		using var _ = painter.Scope();

		if ( borealis?.Target is not { } target )
		{
			painter.Fill = Color.Black;
			painter.Rect( rect );
			return;
		}

		painter.ActiveContext.State.HardEdges = true;
		painter.Texture( target, rect, Color.White, target.Size == rect.Size ? FilterMode.Point : FilterMode.Bilinear );
	}

	// A camera can leave any alpha behind, which would let the window show through. This adds nothing but alpha.
	static CommandList opaque;

	static CommandList MakeOpaque()
	{
		var list = new CommandList( "Scene view alpha" );
		using var painter = Painter.Begin( list, new Rect( 0, 0, 16384, 16384 ) );
		painter.BlendMode = BlendMode.Lighten;
		painter.Fill = Color.Black;
		painter.ActiveContext.State.HardEdges = true;
		painter.Rect( new Rect( 0, 0, 16384, 16384 ) );
		return list;
	}

	static readonly Action DrawNoOverlay = () => opaque.ExecuteOnRenderThread();

	static readonly Action DrawGameOverlay = () =>
	{
		Graphics.RenderOverlay();
		opaque.ExecuteOnRenderThread();
	};

	/// <summary>Samples per pixel the widget's scenes render with: the setting, as the device allows it.</summary>
	static int SampleCount() => Graphics.RenderMultiSampleToNum( Graphics.BestMultisampleType( RenderSettings.Instance.AntiAliasQuality.ToEngine() ) );
}
