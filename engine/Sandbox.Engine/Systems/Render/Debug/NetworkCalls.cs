namespace Sandbox;

internal static partial class DebugOverlay
{
	public class NetworkCalls
	{
		private const string FontName = "Roboto Mono";
		private const int FontWeight = 600;

		private const int MaxRows = 10;

		internal enum Direction { Received, Sent, Both }

		/// <summary>
		/// Which way to show, or null for what matters here: sent on the host, received on a client.
		/// </summary>
		internal static Direction? Showing;

		internal static Direction Shown => Showing ?? (Networking.IsHost ? Direction.Sent : Direction.Received);

		static readonly Dictionary<string, string> ShortNames = new();
		static readonly List<KeyValuePair<string, NetworkDebugSystem.MessageStats>> SortedStats = new( MaxRows + 1 );

		static string GetShortName( string name )
		{
			if ( ShortNames.TryGetValue( name, out var shortName ) )
				return shortName;

			var last = name.LastIndexOf( '.' );
			var previous = last > 0 ? name.LastIndexOf( '.', last - 1 ) : -1;
			shortName = last < 0 ? name : name[(previous + 1)..];

			ShortNames[name] = shortName;
			return shortName;
		}

		internal static void Draw( Painter painter, ref Vector2 position )
		{
			var system = NetworkDebugSystem.Current;
			if ( system is null )
				return;

			var shown = Shown;

			if ( shown != Direction.Sent )
			{
				if ( DrawStats( painter, "Received RPCs (uncompressed)", system.InboundStats, ref position ) )
					position.y += 18;

				if ( DrawStats( painter, "Received Sync Vars (uncompressed)", system.SyncVarInboundStats, ref position ) )
					position.y += 18;

				// Compressed, by RPC method or message type
				if ( DrawStats( painter, "Received Messages (compressed)", system.WireInboundStats, ref position, saved: true ) )
					position.y += 18;
			}

			if ( shown != Direction.Received )
			{
				if ( DrawStats( painter, "Sent RPCs (uncompressed)", system.OutboundStats, ref position ) )
					position.y += 18;

				if ( DrawStats( painter, "Sent Sync Vars (uncompressed)", system.SyncVarOutboundStats, ref position ) )
					position.y += 18;

				// Once for each connection, both sizes
				DrawStats( painter, "Sent Messages (compressed, per connection)", system.WireOutboundStats, ref position, saved: true );
			}
		}

		static string Size( long bytes ) => bytes switch
		{
			>= 1024 * 1024 => $"{bytes / (1024f * 1024f):0.0} MB",
			>= 1024 => $"{bytes / 1024f:0.0} KB",
			_ => $"{bytes} B"
		};

		private static bool DrawStats( Painter painter, string title, Dictionary<string, NetworkDebugSystem.MessageStats> stats, ref Vector2 position, bool saved = false )
		{
			if ( stats is not { Count: > 0 } )
				return false;

			var sortedStats = SortedStats;
			sortedStats.Clear();
			var totalBytesAll = 0;

			foreach ( var kv in stats )
			{
				totalBytesAll += kv.Value.TotalBytes;

				var index = sortedStats.Count;
				while ( index > 0 && sortedStats[index - 1].Value.TotalBytes < kv.Value.TotalBytes )
					index--;

				if ( index >= MaxRows )
					continue;

				sortedStats.Insert( index, kv );
				if ( sortedStats.Count > MaxRows )
					sortedStats.RemoveAt( MaxRows );
			}

			var x = position.x;
			var y = position.y;

			var header = new TextRendering.Scope( title, Color.Yellow, 13, FontName, FontWeight )
			{
				Outline = new TextRendering.Outline { Color = Color.Black, Enabled = true, Size = 2 }
			};

			DebugOverlay.DrawText( painter, header, new Rect( x, y, 300f, 14f ), TextFlag.LeftTop );
			y += 24;

			var biggestNameWidth = 0f;

			foreach ( var (name, _) in sortedStats )
			{
				var shortName = GetShortName( name );
				var scope = new TextRendering.Scope( shortName, Color.White, 11, FontName, FontWeight );
				var size = scope.Measure();

				if ( size.x > biggestNameWidth )
					biggestNameWidth = size.x;
			}

			const float barMaxWidth = 50f;
			var colName = x + barMaxWidth + 6f;
			var colNameWidth = MathF.Max( 180f, biggestNameWidth + 8f );
			var colCalls = colName + colNameWidth + 16f;
			const float colCallsWidth = 50f;
			var colKB = colCalls + colCallsWidth + 16f;
			const float colKBWidth = 60f;
			var colPercent = colKB + colKBWidth + 16f;
			const float colPercentWidth = 60f;
			var colAverage = colPercent + colPercentWidth + 16f;
			const float colAverageWidth = 70f;
			var colPeak = colAverage + colAverageWidth + 16f;
			const float colPeakWidth = 70f;
			var colSaved = colPeak + colPeakWidth + 16f;
			const float colSavedWidth = 60f;

			var headerDim = Color.White;
			var headerScope = new TextRendering.Scope( "", headerDim, 10, FontName, 700 )
			{
				Outline = new TextRendering.Outline { Color = Color.Black, Enabled = true, Size = 2 },
				Text = "NAME"
			};

			DebugOverlay.DrawText( painter, headerScope, new Rect( colName, y, colNameWidth, 12f ), TextFlag.LeftCenter );
			headerScope.Text = "CALLS";
			DebugOverlay.DrawText( painter, headerScope, new Rect( colCalls, y, colCallsWidth, 12f ), TextFlag.RightCenter );
			headerScope.Text = "TOTAL";
			DebugOverlay.DrawText( painter, headerScope, new Rect( colKB, y, colKBWidth, 12f ), TextFlag.RightCenter );
			headerScope.Text = "SHARE";
			DebugOverlay.DrawText( painter, headerScope, new Rect( colPercent, y, colPercentWidth, 12f ), TextFlag.RightCenter );
			headerScope.Text = "AVG";
			DebugOverlay.DrawText( painter, headerScope, new Rect( colAverage, y, colAverageWidth, 12f ), TextFlag.RightCenter );
			headerScope.Text = "MAX";
			DebugOverlay.DrawText( painter, headerScope, new Rect( colPeak, y, colPeakWidth, 12f ), TextFlag.RightCenter );

			if ( saved )
			{
				headerScope.Text = "SAVED";
				DebugOverlay.DrawText( painter, headerScope, new Rect( colSaved, y, colSavedWidth, 12f ), TextFlag.RightCenter );
			}

			y += 14;

			foreach ( var (name, stat) in sortedStats )
			{
				var pct = totalBytesAll > 0 ? (stat.TotalBytes / (float)totalBytesAll) : 0f;
				var color = pct switch
				{
					>= 0.5f => Color.Red.WithAlpha( 0.9f ),
					>= 0.25f => Color.Orange.WithAlpha( 0.9f ),
					>= 0.1f => Color.Yellow.WithAlpha( 0.9f ),
					_ => Color.White.WithAlpha( 0.9f )
				};

				var barHeight = 10f;
				var barWidth = barMaxWidth * pct;
				var rowHeight = 14f;

				painter.Fill = color.WithAlpha( 0.4f );
				painter.Stroke = Stroke.None;
				painter.Rect( new Rect( x, y + (rowHeight / 2f) - (barHeight / 2f), barWidth, barHeight ).SnapToGrid() );

				var shortName = GetShortName( name );
				var outline = new TextRendering.Outline
				{
					Color = Color.Black,
					Enabled = true,
					Size = 2
				};

				var scope = new TextRendering.Scope( shortName, color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colName, y, colNameWidth, rowHeight ), TextFlag.LeftCenter );

				scope = new TextRendering.Scope( $"{stat.TotalCalls:N0}x", color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colCalls, y, colCallsWidth, rowHeight ), TextFlag.RightCenter );

				scope = new TextRendering.Scope( $"{stat.TotalBytes / 1024f:0.0} KB", color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colKB, y, colKBWidth, rowHeight ), TextFlag.RightCenter );

				scope = new TextRendering.Scope( $"{pct * 100f:0.0}%", color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colPercent, y, colPercentWidth, rowHeight ), TextFlag.RightCenter );

				// Per message, over everything recorded
				scope = new TextRendering.Scope( Size( stat.TotalCalls > 0 ? stat.TotalBytes / stat.TotalCalls : 0 ), color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colAverage, y, colAverageWidth, rowHeight ), TextFlag.RightCenter );

				scope = new TextRendering.Scope( Size( stat.PeakBytes ), color, 11, FontName, FontWeight ) { Outline = outline };
				DebugOverlay.DrawText( painter, scope, new Rect( colPeak, y, colPeakWidth, rowHeight ), TextFlag.RightCenter );

				// What compression saved over the decoded size. A dash for messages too small to compress, whose header byte saves nothing
				if ( saved && stat.DecodedBytes > 0 )
				{
					var percent = (1 - stat.TotalBytes / (double)stat.DecodedBytes) * 100;
					scope = new TextRendering.Scope( percent >= 0.5 ? $"{percent:0}%" : "-", color, 11, FontName, FontWeight ) { Outline = outline };
					DebugOverlay.DrawText( painter, scope, new Rect( colSaved, y, colSavedWidth, rowHeight ), TextFlag.RightCenter );
				}

				y += rowHeight;
			}

			position.y = y;
			return true;
		}
	}
}
