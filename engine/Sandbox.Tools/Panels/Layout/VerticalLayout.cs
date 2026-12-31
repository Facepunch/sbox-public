using System;

namespace Editor;

/// <summary>
/// Items stacked top to bottom at the heights they want, the width of the layout, with nothing stretched to fill it.
/// </summary>
internal class VerticalLayout : Layout
{
	public override Layout Add( Layout layout )
	{
		Assert.IsValid( layout );
		AddItem( layout );
		return layout;
	}

	private protected override Measurements Measure()
	{
		var width = 0;
		var height = 0;
		var shown = 0;

		foreach ( var item in Items )
		{
			var hint = item.Hint;
			width = Math.Max( width, hint.Width );
			height += hint.Height;
			if ( !item.IsEmpty ) shown++;
		}

		height += Math.Max( 0, shown - 1 ) * (int)Spacing;

		var size = new LayoutSize( width, height );
		return new( size, size, new( LayoutSize.Unlimited, LayoutSize.Unlimited ), true, true, false );
	}

	private protected override void Arrange( LayoutRect rect )
	{
		var y = rect.Y;

		foreach ( var item in Items.ToArray() )
		{
			var height = item.HintHeightAt( rect.Width );
			item.SetGeometry( new( rect.X, y, rect.Width, height ) );
			if ( !item.IsEmpty ) y += height + (int)Spacing;
		}
	}
}
