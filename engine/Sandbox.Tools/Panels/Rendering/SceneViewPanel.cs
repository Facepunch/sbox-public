using Sandbox.UI;

namespace Editor;

/// <summary>
/// Draws the picture a <see cref="SceneRenderingWidget"/> renders, under the widgets inside it.
/// </summary>
internal sealed class SceneViewPanel : WidgetPanel
{
	readonly SceneRenderingWidget _view;

	public SceneViewPanel( SceneRenderingWidget view ) : base( view )
	{
		_view = view;
	}

	public override void Tick() => _view.OnPanelTick( this );

	public override void OnDraw( Painter painter ) => _view.DrawTarget( painter, new Rect( 0, Box.Rect.Size ) );
}
