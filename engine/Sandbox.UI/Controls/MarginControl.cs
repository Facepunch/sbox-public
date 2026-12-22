namespace Sandbox.UI;

/// <summary>
/// Edits the four edges of a margin in a panel property sheet.
/// </summary>
[CustomEditor( typeof( Margin ) )]
[StyleSheet.Inline( "margin-control", "MarginControl { flex: 1; gap: 3px; } MarginControl NumberEntry { flex: 1; min-width: 0; }" )]
public sealed class MarginControl : BaseControl
{
	/// <summary>
	/// Give the four edge fields the full width of the row.
	/// </summary>
	public override bool IsWideMode => true;

	/// <summary>
	/// Bind each number entry to its corresponding edge.
	/// </summary>
	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( Property is null || !Property.TryGetAsObject( out var margin ) ) return;

		foreach ( var edge in new[] { nameof( Margin.Left ), nameof( Margin.Top ), nameof( Margin.Right ), nameof( Margin.Bottom ) } )
		{
			AddChild( new NumberEntry { Prefix = edge[..1], Tooltip = edge, Property = margin.GetProperty( edge ) } );
		}
	}
}
