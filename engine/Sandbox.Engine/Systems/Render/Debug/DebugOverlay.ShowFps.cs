using System.Globalization;
using Sandbox.Diagnostics;
using Sandbox.UI;

namespace Sandbox;

internal static partial class DebugOverlay
{
	/// <summary>
	/// <c>cl_showfps</c>: a small performance readout in the top left corner, in the game and the editor's play mode. Each
	/// level keeps everything below it: 1 the frame rate; 2 the frame time and the 1% low; 3 the main thread's and the render
	/// thread's CPU time and the GPU's; 4 a frame time graph, memory, resolution and the renderer's draw counts.
	/// It reads what the engine already measures (<see cref="DevTools.Frames"/>, the Borealis thread timings, the video memory
	/// and frame stats), refreshes its numbers a few times a second and allocates nothing once warm. At 0 it does nothing.
	/// </summary>
	internal static class ShowFps
	{
		[ConVar( "cl_showfps", ConVarFlags.Saved, Min = 0, Max = MaxLevel, Help = "Performance overlay. 0 off, 1 fps, 2 frame time and 1% low, 3 CPU and GPU times, 4 graph, memory and draws" )]
		internal static int Level { get; set; }

		internal const int MaxLevel = 4;

		static readonly ShowFpsReadout readout = new();
		static readonly PerformanceStats.Timings MainCpu = PerformanceStats.Timings.Get( "Borealis main thread CPU" );
		static readonly PerformanceStats.Timings RenderCpu = PerformanceStats.Timings.Get( "Borealis render thread CPU" );
		static int _shown;
		static ulong _drawnFrame;

		const float FontSize = 12, Pad = 6, Margin = 8, GraphHeight = 36;
		static readonly Color Background = new( 0.05f, 0.05f, 0.05f, 0.8f );
		static readonly Color LabelColor = new( 0.58f, 0.58f, 0.58f );
		static readonly Color UnitColor = new( 0.46f, 0.46f, 0.46f );
		static readonly Color GraphColor = new( 0.62f, 0.62f, 0.62f );
		static readonly Color BudgetLineColor = new( 1f, 1f, 1f, 0.18f );
		internal static readonly Color Amber = new( 1f, 0.68f, 0.2f );
		internal static readonly Color Red = new( 1f, 0.3f, 0.25f );

		const string Font = "Roboto Mono";
		const int Weight = 500;

		// The panel's text as glyph instances, built when the numbers, the level or the size change and handed to the painter
		// as they are every other frame: walking a layout's glyphs costs far more than drawing them
		static readonly List<GPUBoxInstance> _text = new( 256 );
		static (int Refresh, int Level, float ScreenHeight) _textBuiltFor;

		// Our own hold on each layout. The text cache drops one that isn't drawn through it for two frames, and making it again
		// allocates; these are only used when the text is built, a few times a second
		static readonly TextRendering.TextBlock[] _chars = new TextRendering.TextBlock[128];
		static readonly Dictionary<string, TextRendering.TextBlock> _labels = new();
		static float _blocksSize, _advance;

		/// <summary>
		/// Draws the overlay for the current level, and moves <paramref name="pos"/> below it so other overlays don't cover it.
		/// </summary>
		internal static void Draw( Painter painter, ref Vector2 pos )
		{
			var level = Math.Min( Level, MaxLevel );
			if ( level <= 0 || Application.IsHeadless || Screen.Width <= 64 || Screen.Height <= 64 ) return;

			// Turned on or up: start from now, not from whatever the frame ring held when it was last shown
			var frame = Application.FrameCount;
			if ( level > _shown || frame != _drawnFrame + 1 ) readout.Reset( DevTools.Frames );
			_shown = level;
			_drawnFrame = frame;

			readout.Update( DevTools.Frames, RealTime.NowDouble, level, MainCpu, RenderCpu );
			if ( level >= 4 ) readout.UpdateGraph( DevTools.Frames );

			// Sized like the UI, relative to 1080p, but never so small it can't be read
			var scale = MathF.Max( Screen.Height / 1080f, 0.85f );
			var size = MathF.Round( FontSize * scale );
			if ( size != _blocksSize ) MakeBlocks( size );

			float adv = _advance, line = MathF.Ceiling( size * 1.4f ), pad = MathF.Round( Pad * scale ), margin = MathF.Round( Margin * scale );
			int labelChars = level == 1 ? 4 : 7, valueChars = level >= 4 ? 9 : level == 1 ? 4 : 6, unitChars = level == 1 ? 0 : 4;
			var rows = readout.RowCount( level );
			var graphHeight = level >= 4 ? MathF.Round( GraphHeight * scale ) + pad : 0;
			var panel = new Rect( margin, margin, MathF.Round( pad * 2 + adv * (labelChars + valueChars + unitChars) ), pad * 2 + line * rows + graphHeight );

			var builtFor = (readout.Refreshes, level, Screen.Height);
			if ( builtFor != _textBuiltFor )
			{
				_textBuiltFor = builtFor;
				_text.Clear();
				var y = panel.Top + pad;
				var labelX = panel.Left + pad;
				var valueRight = labelX + adv * (labelChars + valueChars);
				for ( int r = 0; r < rows; r++ )
				{
					ref readonly var row = ref readout.Rows[r];
					AddText( Label( row.Label ), labelX, y, LabelColor );
					var text = row.Text;
					var x = valueRight - adv * text.Length;
					for ( int i = 0; i < text.Length; i++ )
					{
						var c = text[i];
						if ( c > 32 && c < 127 ) AddText( _chars[c] ??= Block( Glyph( c ), size ), x + adv * i, y, row.Color );
					}

					if ( unitChars > 0 ) AddText( Label( row.Unit ), valueRight + adv, y, UnitColor );
					y += line;
				}
			}

			painter.Fill = Background;
			painter.Stroke = Stroke.None;
			painter.Rect( panel );
			painter.Glyphs( _text, BlendMode.Normal, default );

			if ( level >= 4 )
				DrawGraph( painter, new Rect( panel.Left + pad, panel.Bottom - graphHeight, panel.Width - pad * 2, graphHeight - pad ) );

			pos.y = MathF.Max( pos.y, panel.Bottom + OverlaySpacing );
		}

		/// <summary>
		/// The layouts for a text size, and the monospace advance: what a second character adds to the first.
		/// </summary>
		static void MakeBlocks( float size )
		{
			_blocksSize = size;
			Array.Clear( _chars );
			_labels.Clear();
			_advance = Block( "00", size ).Layout.MeasuredWidth - Block( "0", size ).Layout.MeasuredWidth;
		}

		static TextRendering.TextBlock Block( string text, float size )
			=> TextRendering.GetOrCreateTextBlock( new TextRendering.Scope( text, Color.White, size, Font, Weight ), TextFlag.LeftTop );

		static TextRendering.TextBlock Label( string text )
		{
			if ( string.IsNullOrEmpty( text ) ) return null;
			if ( !_labels.TryGetValue( text, out var block ) ) _labels[text] = block = Block( text, _blocksSize );
			return block;
		}

		// A string per printable character, made the first time each is shown
		static readonly string[] _glyphs = new string[128];
		static string Glyph( char c ) => _glyphs[c] ??= c.ToString();

		static void AddText( TextRendering.TextBlock block, float x, float y, Color color )
		{
			if ( block?.Layout is null ) return;
			var options = GpuFontText.Options.Default;
			options.TextColor = color;
			GpuFontText.Build( block.Layout, new Vector2( MathF.Floor( x ), MathF.Floor( y ) ) + block.BlockOrigin, options, _text );
		}

		static void DrawGraph( Painter painter, Rect area )
		{
			var columns = readout.Graph;
			var budget = readout.BudgetMs;
			var top = budget * 2;
			var w = area.Width / columns.Length;

			painter.Fill = BudgetLineColor;
			painter.Rect( new Rect( area.Left, MathF.Round( area.Bottom - area.Height * 0.5f ), area.Width, 1 ) );

			for ( int i = 0; i < columns.Length; i++ )
			{
				var ms = columns[i];
				if ( ms <= 0 ) continue;
				var h = MathF.Max( 1, MathF.Round( area.Height * MathF.Min( ms / top, 1 ) ) );
				painter.Fill = ShowFpsReadout.Over( ms, budget, GraphColor );
				painter.Rect( new Rect( area.Left + MathF.Floor( w * i ), area.Bottom - h, MathF.Max( 1, MathF.Floor( w * (i + 1) ) - MathF.Floor( w * i ) - 1 ), h ) );
			}
		}
	}

	/// <summary>
	/// <see cref="ShowFps"/>'s numbers: averaged over each refresh, formatted into fixed buffers, and the frame time graph's
	/// columns. Nothing here allocates once made.
	/// </summary>
	internal sealed class ShowFpsReadout
	{
		/// <summary>How often the numbers change, in seconds.</summary>
		internal const double RefreshSeconds = 0.25;

		/// <summary>The window the 1% low is taken over, in seconds (and at most the frame ring's length).</summary>
		internal const float LowWindowMs = 5000;

		/// <summary>The graph's span, in seconds, and its columns: each the slowest frame in its slice.</summary>
		internal const float GraphSpanMs = 3000;
		internal const int GraphColumns = 72;

		internal const int MaxRows = 11;

		internal struct Row
		{
			public string Label;
			public string Unit;
			public Color Color;
			internal char[] Buffer;
			internal int Length;
			public readonly ReadOnlySpan<char> Text => Buffer.AsSpan( 0, Length );
		}

		internal readonly Row[] Rows = new Row[MaxRows];
		internal readonly float[] Graph = new float[GraphColumns];
		readonly float[] _scratch = new float[DevTools.FrameHistory.Capacity];

		long _seen;
		double _nextRefresh;

		/// <summary>The latest refresh's numbers, for tests and the graph.</summary>
		internal float Fps, FrameMs, LowFps, MainMs, RenderMs, GpuMs, BudgetMs = 1000f / 60;
		internal int Refreshes;

		/// <summary>
		/// The budget a frame time is judged against, in ms: the frame rate cap's, or 60 fps uncapped. Read at each refresh;
		/// tests set it.
		/// </summary>
		internal Func<float> Budget = DefaultBudget;

		/// <summary>The level 4 extras, read at each refresh; tests replace them.</summary>
		internal Func<ShowFpsReadout, bool> ReadExtras = DefaultExtras;
		internal long HeapBytes;
		internal ulong VramUsed, VramBudget;
		internal int ScreenWidth, ScreenHeight;
		internal double Draws, Triangles;

		public ShowFpsReadout()
		{
			for ( int i = 0; i < Rows.Length; i++ ) Rows[i].Buffer = new char[16];
		}

		static float DefaultBudget()
		{
			var fps = EngineLoop.FrameRateLimit.FramesPerSecond;
			return fps > 0 ? (float)(1000 / fps) : 1000f / 60;
		}

		static bool DefaultExtras( ShowFpsReadout r )
		{
			r.HeapBytes = GC.GetTotalMemory( false );
			r.VramUsed = Graphics.VideoMemoryUsed;
			r.VramBudget = Graphics.VideoMemoryBudget;
			r.ScreenWidth = (int)Screen.Width;
			r.ScreenHeight = (int)Screen.Height;
			var stats = FrameStats.Current;
			r.Draws = stats.DrawCalls;
			r.Triangles = stats.TrianglesRendered;
			return true;
		}

		/// <summary>How many rows a level shows.</summary>
		internal int RowCount( int level ) => level switch
		{
			<= 0 => 0,
			1 => 1,
			2 => 3,
			3 => 6,
			_ => MaxRows,
		};

		/// <summary>
		/// Start over: frames already in the ring aren't counted, and the next <see cref="Update"/> refreshes once there's one.
		/// </summary>
		internal void Reset( DevTools.FrameHistory frames )
		{
			_seen = frames.Count > 0 ? frames.Number( 0 ) : 0;
			_nextRefresh = 0;
			Array.Clear( Graph );
		}

		/// <summary>
		/// Once a frame: when a refresh is due, average the frames since the last one and format the rows for
		/// <paramref name="level"/>. Returns whether it refreshed.
		/// </summary>
		internal bool Update( DevTools.FrameHistory frames, double now, int level, PerformanceStats.Timings mainCpu, PerformanceStats.Timings renderCpu )
		{
			if ( now < _nextRefresh || frames.Count == 0 ) return false;

			var newest = frames.Number( 0 );
			var n = (int)Math.Min( newest - _seen, frames.Count );
			if ( n <= 0 ) return false;
			_seen = newest;
			_nextRefresh = now + RefreshSeconds;
			Refreshes++;

			BudgetMs = Budget();

			double frameSum = 0, gpuSum = 0;
			int gpuFrames = 0;
			for ( int age = 0; age < n; age++ )
			{
				frameSum += frames.FrameMs( age );
				var gpu = frames.GpuMs( age );
				if ( gpu > 0 ) { gpuSum += gpu; gpuFrames++; }
			}

			FrameMs = (float)(frameSum / n);
			Fps = FrameMs > 0 ? 1000f / FrameMs : 0;
			GpuMs = gpuFrames > 0 ? (float)(gpuSum / gpuFrames) : 0;
			LowFps = OnePercentLow( frames );
			MainMs = Average( mainCpu, n );
			RenderMs = Average( renderCpu, n );

			int r = 0;
			SetNumber( ref Rows[r++], "fps", Fps, 0, "", FrameColor( FrameMs ) );
			if ( level >= 2 )
			{
				SetNumber( ref Rows[r++], "frame", FrameMs, -1, "ms", FrameColor( FrameMs ) );
				SetNumber( ref Rows[r++], "1% low", LowFps, 0, "fps", FrameColor( LowFps > 0 ? 1000 / LowFps : 0 ) );
			}

			if ( level >= 3 )
			{
				SetNumber( ref Rows[r++], "main", MainMs, -1, "ms", FrameColor( MainMs ) );
				SetNumber( ref Rows[r++], "render", RenderMs, -1, "ms", FrameColor( RenderMs ) );
				SetNumber( ref Rows[r++], "gpu", GpuMs, -1, "ms", FrameColor( GpuMs ) );
			}

			if ( level >= 4 && ReadExtras( this ) )
			{
				SetNumber( ref Rows[r++], "heap", HeapBytes / (1024f * 1024f), 0, "MB", Neutral );

				ref var vram = ref Rows[r++];
				vram.Label = "vram";
				vram.Unit = "GB";
				if ( VramBudget > 0 )
				{
					var used = VramUsed / (1024f * 1024f * 1024f);
					var budget = VramBudget / (1024f * 1024f * 1024f);
					var length = Format( used, 1, vram.Buffer );
					vram.Buffer[length++] = '/';
					length += Format( budget, 1, vram.Buffer.AsSpan( length ) );
					vram.Length = length;
					var fraction = (float)VramUsed / VramBudget;
					vram.Color = fraction > 1 ? ShowFps.Red : fraction > 0.9f ? ShowFps.Amber : Neutral;
				}
				else
				{
					Dash( ref vram );
				}

				ref var res = ref Rows[r++];
				res.Label = "res";
				res.Unit = "";
				res.Color = Neutral;
				ScreenWidth.TryFormat( res.Buffer, out var w, default, CultureInfo.InvariantCulture );
				res.Buffer[w++] = 'x';
				ScreenHeight.TryFormat( res.Buffer.AsSpan( w ), out var h, default, CultureInfo.InvariantCulture );
				res.Length = w + h;

				SetCount( ref Rows[r++], "draws", Draws );
				SetCount( ref Rows[r++], "tris", Triangles );
			}

			return true;
		}

		/// <summary>
		/// Every frame at level 4: the slowest frame in each of the graph's slices of the last <see cref="GraphSpanMs"/>,
		/// newest on the right.
		/// </summary>
		internal void UpdateGraph( DevTools.FrameHistory frames )
		{
			Array.Clear( Graph );
			var slice = GraphSpanMs / GraphColumns;
			float t = 0;
			for ( int age = 0; age < frames.Count; age++ )
			{
				var ms = frames.FrameMs( age );
				var column = GraphColumns - 1 - (int)(t / slice);
				if ( column < 0 ) break;
				if ( ms > Graph[column] ) Graph[column] = ms;
				t += ms;
			}
		}

		/// <summary>
		/// The 1% low: the frame rate over the slowest 1% of the frames in the last <see cref="LowWindowMs"/> (at least one).
		/// </summary>
		float OnePercentLow( DevTools.FrameHistory frames )
		{
			int count = 0;
			float t = 0;
			for ( int age = 0; age < frames.Count && t < LowWindowMs; age++ )
			{
				var ms = frames.FrameMs( age );
				_scratch[count++] = ms;
				t += ms;
			}

			if ( count == 0 ) return 0;
			var span = _scratch.AsSpan( 0, count );
			span.Sort();
			var worst = Math.Max( 1, count / 100 );
			double sum = 0;
			for ( int i = count - worst; i < count; i++ ) sum += span[i];
			return sum > 0 ? (float)(1000 * worst / sum) : 0;
		}

		/// <summary>A timing's average over the last <paramref name="frames"/> flipped frames, or 0 if it wasn't timed.</summary>
		static float Average( PerformanceStats.Timings timing, int frames )
		{
			if ( timing is null ) return 0;
			var history = timing.History;
			var n = Math.Min( frames, history.Size );
			double sum = 0;
			int calls = 0;
			for ( int i = 0; i < n; i++ )
			{
				var f = history[i];
				sum += f.TotalMs;
				calls += f.Calls;
			}

			return calls > 0 && n > 0 ? (float)(sum / n) : 0;
		}

		static readonly Color Neutral = new( 0.9f, 0.9f, 0.9f );

		Color FrameColor( float ms ) => Over( ms, BudgetMs, Neutral );

		/// <summary>
		/// Amber over the frame budget, red over half again; <paramref name="normal"/> otherwise. A frame paced to the cap
		/// lands a little either side of it, so a few percent over still counts as on it.
		/// </summary>
		internal static Color Over( float ms, float budgetMs, Color normal )
			=> ms > budgetMs * 1.5f ? ShowFps.Red : ms > budgetMs * 1.05f ? ShowFps.Amber : normal;

		static void Dash( ref Row row )
		{
			row.Buffer[0] = '-';
			row.Length = 1;
			row.Color = Neutral;
		}

		/// <summary>A number with <paramref name="decimals"/> places; -1 for two under 10 and one from there.</summary>
		static void SetNumber( ref Row row, string label, float value, int decimals, string unit, Color color )
		{
			row.Label = label;
			row.Unit = unit;
			if ( value <= 0 || !float.IsFinite( value ) )
			{
				Dash( ref row );
				return;
			}

			row.Color = color;
			if ( decimals < 0 ) decimals = value < 10 ? 2 : 1;
			row.Length = Format( value, decimals, row.Buffer );
		}

		/// <summary>A count, shortened past five digits: 12345, 123.4K, 12.35M.</summary>
		static void SetCount( ref Row row, string label, double value )
		{
			row.Label = label;
			row.Unit = "";
			row.Color = Neutral;
			if ( value <= 0 ) { Dash( ref row ); return; }

			int length;
			if ( value < 100_000 ) length = Format( (float)value, 0, row.Buffer );
			else if ( value < 1_000_000 ) { length = Format( (float)(value / 1000), 1, row.Buffer ); row.Buffer[length++] = 'K'; }
			else { length = Format( (float)(value / 1_000_000), 2, row.Buffer ); row.Buffer[length++] = 'M'; }
			row.Length = length;
		}

		static readonly string[] Formats = ["F0", "F1", "F2"];

		internal static int Format( float value, int decimals, Span<char> into )
		{
			// Nothing on screen is wider than this: past it, show the cap rather than overflow the column
			if ( value >= 99999 ) value = 99999;
			return value.TryFormat( into, out var written, Formats[decimals], CultureInfo.InvariantCulture ) ? written : 0;
		}
	}
}
