namespace Sandbox.Layout;

/// <summary>
/// Text formatting adapter for a block whose entire content is inline. Unlike a leaf measure function,
/// this owns the layout of the node's descendants. Neither callback may mutate node geometry. Layout
/// can be called speculatively; block dispatch publishes its fragments only in the final layout pass.
/// All coordinates exclude the block's padding/border.
/// </summary>
internal interface IInlineContent
{
	LayoutSize Measure( float width, bool minContent );
	InlineContentLayout Layout( float width );

	/// <summary>
	/// Descendants which are laid out as atomic boxes, in content order. Each must get one fragment covering
	/// its margin box.
	/// </summary>
	IReadOnlyList<LayoutNode> Boxes => Array.Empty<LayoutNode>();

	/// <summary>
	/// The size of each of <see cref="Boxes"/>, given before they're measured or laid out.
	/// <paramref name="final"/> marks the sizes used by the layout being published.
	/// </summary>
	void SetBoxSizes( InlineBoxSize[] sizes, bool final ) { }
}

/// <summary>A shaped fragment owned by a descendant. Text indices are adapter-defined source indices.</summary>
internal readonly record struct InlineFragment( LayoutNode Owner, int TextStart, int TextLength,
	float X, float Y, float Width, float Height );

/// <summary>
/// The final paragraph size, first baseline, and fragments in logical text order. The last baseline is the
/// first one when not given.
/// </summary>
internal sealed record InlineContentLayout( LayoutSize Size, float Baseline, IReadOnlyList<InlineFragment> Fragments,
	float? LastBaseline = null );

/// <summary>The margin box of an atomic box, and how far below its top the surrounding baseline sits.</summary>
internal readonly record struct InlineBoxSize( float Width, float Height, float Baseline );
