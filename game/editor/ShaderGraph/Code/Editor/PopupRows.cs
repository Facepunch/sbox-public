using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>
/// Native popup windows stretch their last frame during a resize. Size the list once using the
/// unfiltered results. VirtualList waits for layout before creating cells, so bind the first
/// screen of buttons immediately and reuse them as the panel scrolls.
/// </summary>
internal sealed class PopupRows<T> : Panel
{
	private readonly Panel content;
	private readonly UI.Button[] rows;
	private readonly Action<UI.Button, T> bind;
	private readonly int rowHeight, visible;
	private IReadOnlyList<T> items;
	private int first, selected = -1;

	internal PopupRows( IReadOnlyList<T> items, int limit, int height, string style, Action<UI.Button, T> bind, Action<T> choose )
	{
		this.bind = bind;
		rowHeight = height;
		visible = Math.Clamp( items.Count, 1, limit );
		Style.Height = visible * rowHeight;
		Style.Overflow = OverflowMode.Scroll;
		Style.FlexDirection = FlexDirection.Column;
		content = Add.Panel();
		content.Style.Position = Sandbox.UI.PositionMode.Relative;
		content.Style.FlexShrink = 0;

		// Allow a partially visible row at both edges.
		rows = new UI.Button[Math.Min( items.Count, visible + 1 )];
		for ( int i = 0; i < rows.Length; i++ )
		{
			var row = content.AddChild<UI.Button>();
			row.AddClass( style );
			row.Style.Position = Sandbox.UI.PositionMode.Absolute;
			row.Style.Height = rowHeight;
			row.Style.Width = Length.Percent( 100 );
			row.AddEventListener( "onclick", () => choose( (T)row.UserData ) );
			rows[i] = row;
		}
		SetItems( items );
	}

	internal void SetItems( IReadOnlyList<T> results )
	{
		items = results;
		content.Style.Height = results.Count * rowHeight;
		ScrollVelocity = ScrollOffset = Vector2.Zero;
		ShowRows( 0 );
	}

	internal void Highlight( int index )
	{
		selected = index;
		var height = rowHeight * ScaleToScreen;
		var top = Math.Max( 0, index + 1 - visible ) * height;
		ScrollVelocity = Vector2.Zero;
		ScrollOffset = new( 0, Math.Clamp( ScrollOffset.y, top, index * height ) );
		UpdateScroll();
		for ( int i = 0; i < rows.Length; i++ ) rows[i].SetClass( "chosen", first + i == selected );
	}

	public override void Tick()
	{
		base.Tick();
		UpdateScroll();
	}

	private void UpdateScroll()
	{
		var start = Math.Max( 0, (int)(ScrollOffset.y * ScaleFromScreen / rowHeight) );
		if ( first != start ) ShowRows( start );
	}

	private void ShowRows( int start )
	{
		first = start;
		for ( int i = 0; i < rows.Length; i++ )
		{
			var row = rows[i];
			int index = first + i;
			row.Style.Display = index < items.Count ? DisplayMode.Flex : DisplayMode.None;
			if ( index >= items.Count ) continue;
			row.Style.Top = index * rowHeight;
			row.UserData = items[index];
			row.SetClass( "chosen", index == selected );
			bind( row, items[index] );
		}
	}
}
