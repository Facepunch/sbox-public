namespace Sandbox.Layout;

/// <summary>Block sizing around an externally shaped inline formatting context.</summary>
internal static class InlineLayout
{
	internal static void Compute( LayoutNode node, float width, float height, Direction direction,
		SizingMode widthMode, SizingMode heightMode, float ownerWidth, float ownerHeight, bool performLayout,
		int depth, uint generationCount )
	{
		ref var layout = ref node.Layout;
		var left = layout.Padding( PhysicalEdge.Left ) + layout.Border( PhysicalEdge.Left );
		var top = layout.Padding( PhysicalEdge.Top ) + layout.Border( PhysicalEdge.Top );
		var horizontal = left + layout.Padding( PhysicalEdge.Right ) + layout.Border( PhysicalEdge.Right );
		var vertical = top + layout.Padding( PhysicalEdge.Bottom ) + layout.Border( PhysicalEdge.Bottom );
		var boxes = node.InlineContent.Boxes;
		var innerHeight = heightMode == SizingMode.StretchFit ? MathF.Max( 0, height - vertical ) : Num.Undefined;
		if ( widthMode != SizingMode.StretchFit )
		{
			var boxMode = widthMode == SizingMode.MinContent ? SizingMode.MinContent : SizingMode.MaxContent;
			SizeBoxes( node, boxes, Num.Undefined, innerHeight, direction, boxMode, false, depth, generationCount );
			var intrinsic = node.InlineContent.Measure( float.NaN, widthMode == SizingMode.MinContent ).Width + horizontal;
			width = widthMode == SizingMode.FitContent ? MathF.Min( width, intrinsic ) : intrinsic;
		}
		width = LayoutAlgorithm.BoundAxis( node, FlexDirection.Row, direction, width, ownerWidth, ownerWidth );
		var innerWidth = MathF.Max( 0, width - horizontal );
		// Baseline is needed during measurement too. The adapter returns results, but only a final pass
		// publishes descendant boxes. A speculative flex/grid probe must not replace interactive geometry.
		SizeBoxes( node, boxes, innerWidth, innerHeight, direction, SizingMode.FitContent, performLayout, depth, generationCount );
		var result = node.InlineContent.Layout( innerWidth );
		var contentHeight = result.Size.Height + vertical;
		if ( heightMode != SizingMode.StretchFit )
			height = heightMode == SizingMode.FitContent && node.Style.Overflow == Overflow.Scroll
				? MathF.Min( height, contentHeight ) : contentHeight;
		height = LayoutAlgorithm.BoundAxis( node, FlexDirection.Column, direction, height, ownerHeight, ownerWidth );
		layout.SetMeasuredDimension( Dimension.Width, width );
		layout.SetMeasuredDimension( Dimension.Height, height );
		layout.InlineBaseline = top + result.Baseline;
		layout.InlineLastBaseline = top + (result.LastBaseline ?? result.Baseline);
		layout.MarginsCanCollapseThrough = false;
		layout.MarginTopSet = default;
		layout.MarginBottomSet = default;
		layout.HadOverflow = result.Size.Width > innerWidth || contentHeight > height;
		if ( !performLayout ) return;

		foreach ( var child in node.Children )
			Publish( child, result.Fragments, 0, 0, left, top, direction, innerWidth, innerHeight );

		// Boxes can hold absolute descendants which we contain
		if ( boxes.Count > 0 && (node.Style.PositionType != PositionType.Static || node.AlwaysFormsContainingBlock || depth == 1) )
		{
			LayoutAlgorithm.LayoutAbsoluteDescendants( node, node, widthMode, direction, depth, generationCount, 0, 0,
				width - layout.Border( PhysicalEdge.Left ) - layout.Border( PhysicalEdge.Right ),
				height - layout.Border( PhysicalEdge.Top ) - layout.Border( PhysicalEdge.Bottom ) );
		}
	}

	/// <summary>
	/// Lay out each box at its own size, shrinking to fit its content, and give the margin box sizes to the content.
	/// </summary>
	private static void SizeBoxes( LayoutNode node, IReadOnlyList<LayoutNode> boxes, float ownerWidth, float ownerHeight,
		Direction direction, SizingMode autoWidthMode, bool performLayout, int depth, uint generationCount )
	{
		if ( boxes.Count == 0 ) return;

		var sizes = new InlineBoxSize[boxes.Count];
		for ( int i = 0; i < boxes.Count; i++ )
		{
			var box = boxes[i];
			box.ProcessDimensions();
			var style = box.Style;
			var marginX = Num.UnwrapOrDefault( style.ComputeMargin( PhysicalEdge.Left, direction ).Resolve( ownerWidth ), 0 )
				+ Num.UnwrapOrDefault( style.ComputeMargin( PhysicalEdge.Right, direction ).Resolve( ownerWidth ), 0 );
			var marginY = Num.UnwrapOrDefault( style.ComputeMargin( PhysicalEdge.Top, direction ).Resolve( ownerWidth ), 0 )
				+ Num.UnwrapOrDefault( style.ComputeMargin( PhysicalEdge.Bottom, direction ).Resolve( ownerWidth ), 0 );

			var width = Num.Undefined;
			var widthMode = autoWidthMode;
			if ( box.HasDefiniteLength( Dimension.Width, ownerWidth ) )
			{
				width = box.GetResolvedDimension( direction, Dimension.Width, ownerWidth, ownerWidth );
				widthMode = SizingMode.StretchFit;
			}
			else if ( autoWidthMode == SizingMode.FitContent )
			{
				width = MathF.Max( 0, ownerWidth - marginX );
			}

			var height = Num.Undefined;
			var heightMode = SizingMode.MaxContent;
			if ( box.HasDefiniteLength( Dimension.Height, ownerHeight ) )
			{
				height = box.GetResolvedDimension( direction, Dimension.Height, ownerHeight, ownerWidth );
				heightMode = SizingMode.StretchFit;
			}

			if ( Num.IsDefined( style.AspectRatio ) && (widthMode == SizingMode.StretchFit) != (heightMode == SizingMode.StretchFit) )
			{
				var contentBox = style.BoxSizing == BoxSizing.ContentBox;
				var paddingAndBorderRow = LayoutAlgorithm.PaddingAndBorderForAxis( box, FlexDirection.Row, direction, ownerWidth );
				var paddingAndBorderColumn = LayoutAlgorithm.PaddingAndBorderForAxis( box, FlexDirection.Column, direction, ownerWidth );
				if ( widthMode == SizingMode.StretchFit )
					height = LayoutAlgorithm.WidthToHeight( width, style.AspectRatio, contentBox, paddingAndBorderRow, paddingAndBorderColumn );
				else
					width = LayoutAlgorithm.HeightToWidth( height, style.AspectRatio, contentBox, paddingAndBorderRow, paddingAndBorderColumn );

				widthMode = heightMode = SizingMode.StretchFit;
			}

			// A baseline inside the box needs its descendants positioned, even while we're only measuring. That
			// replaces published geometry, so make sure the final pass comes back to publish it again.
			var positionForBaseline = Num.IsDefined( ownerWidth ) && style.Overflow == Overflow.Visible && box.ChildCount > 0;
			if ( positionForBaseline && !performLayout ) node.Layout.CachedLayout = CachedMeasurement.Empty;

			LayoutAlgorithm.CalculateLayoutInternal( box, width + marginX, height + marginY, direction, widthMode, heightMode,
				ownerWidth, ownerHeight, performLayout || positionForBaseline, depth, generationCount );

			var outerWidth = box.Layout.MeasuredDimension( Dimension.Width ) + marginX;
			var outerHeight = box.Layout.MeasuredDimension( Dimension.Height ) + marginY;

			// As in CSS: the last line of text inside, else the bottom margin edge
			var baseline = outerHeight;
			if ( style.Overflow == Overflow.Visible )
			{
				var text = LayoutAlgorithm.CalculateLastTextBaseline( box );
				if ( Num.IsDefined( text ) )
					baseline = text + Num.UnwrapOrDefault( style.ComputeMargin( PhysicalEdge.Top, direction ).Resolve( ownerWidth ), 0 );
			}

			sizes[i] = new InlineBoxSize( outerWidth, outerHeight, baseline );
		}

		node.InlineContent.SetBoxSizes( sizes, performLayout );
	}

	private static void Publish( LayoutNode node,
		IReadOnlyList<InlineFragment> fragments, float parentX, float parentY, float left, float top, Direction direction,
		float ownerWidth, float ownerHeight )
	{
		var owned = new List<InlineFragment>();
		foreach ( var fragment in fragments )
		{
			for ( var owner = fragment.Owner; owner is not null; owner = owner.Owner )
			{
				if ( owner != node ) continue;
				owned.Add( fragment );
				break;
			}
		}
		float x = 0, y = 0, right = 0, bottom = 0;
		if ( owned.Count > 0 )
		{
			x = owned[0].X;
			y = owned[0].Y;
			right = x + owned[0].Width;
			bottom = y + owned[0].Height;
			foreach ( var fragment in owned )
			{
				x = MathF.Min( x, fragment.X );
				y = MathF.Min( y, fragment.Y );
				right = MathF.Max( right, fragment.X + fragment.Width );
				bottom = MathF.Max( bottom, fragment.Y + fragment.Height );
			}
		}
		if ( node.Style.Display == Display.InlineBlock )
		{
			// Already laid out, along with its subtree. SetPosition applies margins and relative offsets.
			node.SetPosition( direction, ownerWidth, ownerHeight );
			node.Layout.SetPosition( PhysicalEdge.Left, node.Layout.Position( PhysicalEdge.Left ) + x - parentX + left );
			node.Layout.SetPosition( PhysicalEdge.Top, node.Layout.Position( PhysicalEdge.Top ) + y - parentY + top );
			node.InlineFragments = owned;
			node.HasNewLayout = true;
			return;
		}

		node.Layout.Reset();
		node.Layout.Direction = direction;
		node.Layout.SetPosition( PhysicalEdge.Left, x - parentX + left );
		node.Layout.SetPosition( PhysicalEdge.Top, y - parentY + top );
		node.Layout.SetDimension( Dimension.Width, right - x );
		node.Layout.SetDimension( Dimension.Height, bottom - y );
		node.Layout.SetMeasuredDimension( Dimension.Width, right - x );
		node.Layout.SetMeasuredDimension( Dimension.Height, bottom - y );
		node.InlineFragments = owned;
		node.HasNewLayout = true;
		node.SetDirty( false );
		foreach ( var child in node.Children ) Publish( child, fragments, x, y, 0, 0, direction, ownerWidth, ownerHeight );
	}
}
