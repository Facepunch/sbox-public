using Sandbox;
using Sandbox.UI;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Let the native popup host fit the content and flip at the display edges.</summary>
[StyleSheet.Inline( "shadergraph-popup", """
	.shadergraph-popup .textentry .content-label.placeholder { color: #a7aeb8; opacity: 1; }
	.shadergraph-popup .textentry { flex-shrink: 0; }
	.shadergraph-popup .colorpickercontrol .buttongroup > .button.active { color: white; }
	.shadergraph-popup.dropdown { background-color: #292d2e; transition: none; }
	.graph-search .buttongroup .button { flex-grow: 1; flex-basis: 0; transition: none; }
	.graph-search .empty { flex-grow: 1; align-items: center; text-align: center; color: #b3bab7; }
	.graph-search .row { overflow: hidden; transition: none; }
	.graph-search .row.chosen:not(:hover) { background-color: #304c69; }
	.graph-search .button-right-column { flex-shrink: 1; min-width: 0; }
	.graph-search .row .button-right-column { flex-direction: row; flex-grow: 1; align-items: center; }
	.graph-search .button-text, .graph-search .button-help { white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
	.graph-search .button-help { margin-left: auto; padding-left: 8px; font-size: 10px; opacity: 0.72; max-width: 44%; }
	.shadergraph-popup.embedded { border-radius: 7px; background-color: #292d2e; box-shadow: 0 5px 16px #0008; }
	.shadergraph-popup.embedded > .caption { font-size: 11px; font-weight: 600; margin-bottom: 6px; white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
	.shadergraph-popup.embedded VectorControl { gap: 4px; }
	.shadergraph-popup.embedded NumberEntry { background-color: #171a1b; border-radius: 5px; }
	.shadergraph-popup.embedded NumberEntry:hover { border-color: #82baff; }
	.shadergraph-popup.embedded NumberEntry > .prefix-label { opacity: 1; width: 19px; margin-right: 5px; }
	.shadergraph-popup.embedded NumberEntry.z > .prefix-label { color: #80b7ff; }
	""" )]
internal sealed class GraphPopup : UI.Popup
{
	public GraphPopup( Panel source, float width, bool alignRight = false, Vector2? cursor = null, bool embedded = false )
	{
		// A socket lives in zoomed and translated canvas content. The host expects surface pixels.
		var anchor = Rect.FromPoints( source.PanelPositionToScreenPosition( Vector2.Zero ),
			source.PanelPositionToScreenPosition( source.Box.Rect.Size ) );
		if ( cursor is {} point ) anchor = new Rect( point, Vector2.Zero );
		else if ( alignRight )
		{
			// Surface windows align the start of the anchor with the popup's left edge.
			var pixels = width * source.ScaleToScreen;
			anchor = new Rect( anchor.Right - pixels, anchor.Top, pixels, anchor.Height );
		}

		AnchorRect = anchor;
		if ( embedded )
		{
			// Numeric drags can leave the popup. Keep input on the canvas surface so
			// crossing the popup edge doesn't stop movement or lose the release.
			PopupSource = source;
			Position = UI.Popup.PositionMode.BelowLeft;
			PopupSourceOffset = 4;
			Parent = source.Ancestors.OfType<ShaderGraphWindow>().First();
			AddClass( "embedded" );
			Style.Position = Sandbox.UI.PositionMode.Absolute;
			Style.ZIndex = 2000;
		}
		else SetPositioning( source, UI.Popup.PositionMode.BelowLeft, cursor == null ? 4 : 0 );
		// Use the editor menu appearance without the game popup's scale and fade.
		RemoveClass( "popup-panel" );
		AddClass( "editor-window shadergraph-popup" );
		Style.Width = width;
		Style.Height = Length.Auto;
		Style.FlexDirection = FlexDirection.Column;
		CloseWhenParentIsHidden = true;
	}

	// A click can add an embedded editor after Tick. Position it from its measured
	// size during layout so even the first paint is on the correct side of the socket.
	public override void OnLayout( ref Rect rect )
	{
		if ( HasClass( "embedded" ) && AnchorRect is {} anchor )
		{
			var gap = PopupSourceOffset * ScaleToScreen;
			var below = anchor.Bottom + gap;
			var above = anchor.Top - gap - rect.Height;
			var y = below + rect.Height > Parent.Box.Rect.Bottom && above >= 0 ? above : below;
			rect.Position = Vector2.Max( Vector2.Zero, new Vector2( anchor.Left, y ) );
		}
		base.OnLayout( ref rect );
	}
}
