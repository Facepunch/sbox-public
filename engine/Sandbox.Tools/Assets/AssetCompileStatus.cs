using System;

namespace Editor;

/// <summary>
/// Asset compiles, as a fixed-width box in the corner of the editor's status bar, so nothing beside it moves as it changes.
/// It reads "Assets" until something compiles, then spins over their progress and says what compiled, for a moment. Assets
/// that fail turn it red and hatched until they build, flashing when they're new. Clicking it opens
/// <see cref="AssetCompilesWindow"/>.
/// </summary>
internal sealed class AssetCompileStatus : Button
{
	/// <summary>
	/// How long it flashes when an asset fails that wasn't failing
	/// </summary>
	const float FlashFor = 3;

	/// <summary>
	/// How long it says what compiled before it reads "Assets" again
	/// </summary>
	const float DoneFor = 4;

	/// <summary>
	/// The longest it usually says. It's as wide as this whatever it says, so nothing beside it moves; longer names are cut
	/// short.
	/// </summary>
	const string Widest = "Compiled 120 assets";

	/// <summary>
	/// The least room either side of what it shows
	/// </summary>
	const float Padding = 8;

	/// <summary>
	/// Room between its icon and its text
	/// </summary>
	const float Spacing = 6;

	const float IconSize = 16;

	static readonly Color Neutral = Color.Parse( "#cccdcd" ).Value;
	static readonly Color Red = Color.Parse( "#c94a4a" ).Value;
	static readonly Color Green = Color.Parse( "#7cc46a" ).Value;

	HashSet<string> failing = new( StringComparer.OrdinalIgnoreCase );
	int version = -1;
	RealTimeUntil flashing;
	RealTimeUntil done;
	string doneText;
	float fill;
	bool animated;

	/// <summary>
	/// Compiles were running last frame
	/// </summary>
	bool compiling;

	/// <summary>
	/// What it says beside its icon
	/// </summary>
	string shown = "";

	public AssetCompileStatus( Widget parent ) : base( parent )
	{
		ToolTip = AssetCompilesWindow.Title;
		Clicked = AssetCompilesWindow.Open;

		// Not held to the height of the status bar's buttons, so it can fill the bar
		SetStyles( "min-height: 0px; max-height: 1000px; padding: 0px;" );
	}

	protected override Vector2 SizeHint()
	{
		Paint.SetDefaultFont();
		return new( Padding * 2 + IconSize + Spacing + MathF.Ceiling( Paint.MeasureText( Widest ).x ), base.SizeHint().y );
	}

	protected override void OnMoved()
	{
		base.OnMoved();
		FillHeight();
	}

	protected override void OnResize() => FillHeight();

	/// <summary>
	/// The status bar lays its items out a few pixels short of its top and bottom. Fill them, so it's a block in the
	/// corner rather than a pill floating in it.
	/// </summary>
	void FillHeight()
	{
		if ( Parent is not { } bar ) return;
		if ( Position.y != 0 ) Position = Position.WithY( 0 );
		if ( Height != bar.Height ) Height = bar.Height;
	}

	enum Look { Idle, Compiling, Done, Failed }

	Look Current => AssetCompiles.Progress is not null ? Look.Compiling : failing.Count > 0 ? Look.Failed : done > 0 ? Look.Done : Look.Idle;

	[EditorEvent.Frame]
	void OnFrame()
	{
		// Not before the editor is up, so a flash isn't missed
		if ( !Visible ) return;

		if ( version != AssetCompiles.Version )
		{
			version = AssetCompiles.Version;
			var now = AssetCompiles.All.Where( x => x.Status is AssetCompiles.Status.Failed or AssetCompiles.Status.Blocked ).Select( x => x.Path ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			if ( now.Any( x => !failing.Contains( x ) ) ) flashing = FlashFor;
			failing = now;
		}

		var progress = AssetCompiles.Progress;
		if ( progress is not null && !compiling ) fill = 0;
		if ( progress is null && compiling ) SayWhatCompiled();
		compiling = progress is not null;
		if ( progress is { } p ) fill = fill.LerpTo( p.Finished / (float)Math.Max( p.Total, 1 ), 0.25f );

		var look = Current;
		var text = look switch
		{
			Look.Compiling => progress.Value.Total <= 1 && AssetCompiles.All.FirstOrDefault( x => x.Status == AssetCompiles.Status.Compiling ) is { } one
				? System.IO.Path.GetFileName( one.Path )
				: $"Compiling {progress.Value.Finished}/{progress.Value.Total}",
			Look.Failed => failing.Count == 1 ? "1 asset failed" : $"{failing.Count} assets failed",
			Look.Done => doneText,
			_ => "Assets",
		};

		if ( text != shown )
		{
			shown = text;
			Update();
		}

		// The spinner turns, the fill eases, a flash pulses and the done text fades; once more after they stop
		var animating = look is Look.Compiling or Look.Done || flashing > 0;
		if ( animating || animated ) Update();
		animated = animating;
	}

	/// <summary>
	/// The compiles stopped. If they all built, say what for a moment.
	/// </summary>
	void SayWhatCompiled()
	{
		var compiled = AssetCompiles.All.Where( x => x.Status == AssetCompiles.Status.Compiled && x.Time >= AssetCompiles.CompilingSince ).ToList();
		if ( compiled.Count == 0 || failing.Count > 0 ) return;

		doneText = compiled.Count == 1 ? System.IO.Path.GetFileName( compiled[0].Path ) : $"Compiled {compiled.Count} assets";
		done = DoneFor;
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.TextAntialiasing = true;
		Paint.ClearPen();

		var look = Current;
		var rect = LocalRect;

		if ( look == Look.Compiling )
		{
			// Blue as far as the compiles have got
			Paint.SetBrush( Theme.Blue.WithAlpha( 0.25f ) );
			Paint.DrawRect( rect );
			Paint.SetBrush( Theme.Blue.WithAlpha( 0.7f ) );
			Paint.DrawRect( rect with { Width = rect.Width * fill } );
		}
		else if ( look == Look.Failed )
		{
			var flash = flashing > 0 ? 0.5f - 0.5f * MathF.Cos( (FlashFor - flashing) * MathF.Tau * 1.5f ) : 0;
			Paint.SetBrush( Color.Lerp( Red, Red.Lighten( 0.45f ), flash ) );
			Paint.DrawRect( rect );
			DrawHatching( rect );
		}
		else
		{
			// Faint, so it reads as a box of its own whatever it says
			Paint.SetBrush( Color.White.WithAlpha( 0.05f ) );
			Paint.DrawRect( rect );
		}

		if ( Paint.HasMouseOver )
		{
			Paint.SetBrush( Color.White.WithAlpha( 0.1f ) );
			Paint.DrawRect( rect );
		}

		var fade = look == Look.Done ? Math.Clamp( done / 0.5f, 0, 1 ) : 1;

		var color = look switch
		{
			Look.Compiling or Look.Failed => Color.White,
			Look.Done => Neutral.WithAlpha( fade ),
			_ => Theme.TextLight,
		};

		// The icon and what it says, centred, and cut short if they don't fit
		Paint.SetDefaultFont();
		var text = Paint.GetElidedText( shown, rect.Width - Padding * 2 - IconSize - Spacing );
		var width = IconSize + Spacing + Paint.MeasureText( text ).x;
		var icon = new Rect( rect.Center.x - width / 2, rect.Top, IconSize, rect.Height );

		if ( look == Look.Compiling )
		{
			DrawSpinner( icon.Center, Color.White );
		}
		else
		{
			Paint.SetPen( look switch { Look.Done => Green.WithAlpha( fade ), Look.Idle => Neutral.WithAlpha( 0.6f ), _ => color } );
			Paint.DrawIcon( icon, look switch { Look.Failed => "error", Look.Done => "check", _ => "category" }, IconSize );
		}

		Paint.SetPen( color );
		Paint.SetDefaultFont();
		Paint.DrawText( new Rect( icon.Right + Spacing, rect.Top, rect.Right - icon.Right - Spacing, rect.Height ), text, TextFlag.LeftCenter );
	}

	/// <summary>
	/// A ring with a quarter of it turning, once a second.
	/// </summary>
	static void DrawSpinner( Vector2 center, Color color )
	{
		Paint.ClearBrush();
		Paint.SetPen( color.WithAlpha( 0.3f ), 2 );
		Paint.DrawCircle( center, 12 );
		Paint.SetPen( color, 2 );
		Paint.DrawArc( center, 6, RealTime.Now * 360 % 360, 90 );
	}

	/// <summary>
	/// Darker diagonal stripes across a rect.
	/// </summary>
	static void DrawHatching( Rect rect )
	{
		Paint.SetPen( Color.Black.WithAlpha( 0.18f ), 4 );
		for ( var x = rect.Left - rect.Height; x < rect.Right; x += 10 )
			Paint.DrawLine( new Vector2( x, rect.Bottom ), new Vector2( x + rect.Height, rect.Top ) );
		Paint.ClearPen();
	}
}
