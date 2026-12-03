using Sandbox.MovieMaker;

namespace Editor.MovieMaker.BlockDisplays;

#nullable enable

/// <summary>
/// Shows a <see cref="PendingSequenceBlock"/> as a progress bar while its movie is imported.
/// Deleting it cancels the import.
/// </summary>
public sealed class PendingSequenceBlockItem : BlockItem<PendingSequenceBlock>, IMovieContextMenu
{
	public new ProjectSequenceTrack Track => (ProjectSequenceTrack)Parent.View.Track;

	bool IMovieItem.MultiSelectable => true;
	MovieTimeRange IMovieItem.TimeRange => Block.TimeRange;

	public PendingSequenceBlockItem()
	{
		HoverEvents = true;
		Selectable = true;

		ToolTip = "Importing movie, delete to cancel.";
	}

	protected override void OnBlockChanged( MovieTimeRange timeRange )
	{
		// Our timeline track can be destroyed without us being told, like after an undo / redo

		if ( !IsValid )
		{
			((BlockItem)this).Block = null!;
			return;
		}

		Update();
	}

	public void ShowContextMenu( EditMode.ContextMenuEvent ev )
	{
		ev.Accepted = true;
		Selected = true;

		ev.Menu.AddHeading( "Importing Sequence" );
		ev.Menu.AddOption( "Cancel Import", "cancel", () => Parent.Session.CancelImport( Block ) );
	}

	protected override void OnPaint()
	{
		var isSelected = Selected;
		var isHovered = Paint.HasMouseOver;

		var color = SequenceBlockItem.GetBackgroundColor( Theme.Primary, isLocked: true, isSelected, isHovered );
		var rect = LocalRect.Shrink( 0f, 0f, 1f, 0f );

		PaintExtensions.PaintFilmStrip( rect, color );

		// Progress so far

		var progressRect = rect with { Width = rect.Width * Block.Progress };

		Paint.SetBrushAndPen( Theme.Primary.WithAlpha( 0.5f ) );
		Paint.DrawRect( progressRect );

		Paint.ClearBrush();
		Paint.SetPen( Theme.Primary.ReadableTextColor() );

		var text = Block.Status is { } status
			? $"{Block.Title} - {status} ({Block.Progress:P0})"
			: $"{Block.Title} ({Block.Progress:P0})";

		var textRect = new Rect( rect.Left + 8f, rect.Top, rect.Width - 16f, rect.Height );

		SequenceBlockItem.TryDrawText( ref textRect, text, icon: "downloading", flags: TextFlag.LeftCenter );
	}

	public override IEnumerable<SnapTarget> GetSnapTargets( MovieTime sourceTime, bool isPrimary ) => [];
}
