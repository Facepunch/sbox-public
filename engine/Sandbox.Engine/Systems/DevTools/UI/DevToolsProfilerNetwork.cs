using Sandbox.UI;

namespace Sandbox.Diagnostics;

// Network messages for the timeline's visible range, received and sent, by name. Follows the range once it has been still for a moment.
internal sealed class DevToolsProfilerNetwork : Panel
{
	const string Columns = "minmax(0, 1fr) 80px 64px 108px 64px";
	const int ShortRows = 8, LongRows = 40;
	readonly DevToolsProfilerTimeline _timeline;
	readonly Label _aside, _hint;
	readonly Panel _tables;
	readonly DevToolsTable _received, _sent;
	Profiler.Capture _capture;
	(double Start, double End) _range, _shown = (-1, -1);
	RealTimeSince _sinceRangeChange;
	bool _expanded;

	internal DevToolsProfilerNetwork( DevToolsProfilerTimeline timeline, DevToolsSection section )
	{
		_timeline = timeline;
		_aside = section.Aside;
		_aside.Tooltip = "Messages each frame handled, counted by name. Message sizes are decoded, before compression. A broadcast counts once. Sync var rows break down the snapshot messages they came in. Wire rows are the same messages compressed, received RPCs by method; sent ones count once per connection.";
		section.Body.AddChild( this );
		AddClass( "profiler-network" );
		_hint = AddChild( new Label( "Record a capture in a network session to see its messages", "hint" ) );
		_tables = AddChild( new Panel( null, "profiler-network-tables hidden" ) );
		_received = _tables.AddChild( new DevToolsTable( Columns, "Received", "Kind", "#Count", "#Bytes", "" ) );
		_sent = _tables.AddChild( new DevToolsTable( Columns, "Sent", "Kind", "#Count", "#Bytes", "" ) );
		_sent.AddClass( "profiler-network-sent" );
	}

	public override void Tick()
	{
		base.Tick();
		if ( !ReferenceEquals( _timeline.Capture, _capture ) )
		{
			_capture = _timeline.Capture;
			_shown = (-1, -1);
			_expanded = false;
		}
		if ( _capture is null ) return;
		var range = (_timeline.RangeStart, _timeline.RangeEnd);
		if ( range != _range ) { _range = range; _sinceRangeChange = 0; }
		if ( _shown != _range && (_shown.Start < 0 || _sinceRangeChange > 0.15f) ) Refresh();
	}

	void Refresh()
	{
		_shown = _range;
		var totals = Profiler.NetworkIn( _capture, _range.Start, _range.End );
		var received = totals.Where( x => !x.Outbound ).ToArray();
		var sent = totals.Where( x => x.Outbound ).ToArray();
		_tables.SetClass( "hidden", totals.Length == 0 );
		_hint.SetClass( "hidden", totals.Length > 0 );
		_hint.Text = _capture.Network.Length == 0 ? "No network messages in this capture" : "No network messages in this range";

		_aside.Text = totals.Length == 0 ? "" : $"received {Summary( received )} · sent {Summary( sent )}{(_capture.NetworkLost > 0 ? $" · {_capture.NetworkLost:N0} messages past the sample limit" : "")}";
		Fill( _received, received );
		Fill( _sent, sent );
	}

	static string Summary( Profiler.NetworkTotal[] rows )
	{
		var messages = rows.Where( x => x.Kind is Profiler.NetworkKind.Message or Profiler.NetworkKind.Rpc ).ToArray();
		var bytes = messages.Sum( x => x.Bytes );
		var wire = rows.Where( x => x.Kind == Profiler.NetworkKind.Wire ).Sum( x => x.Bytes );
		if ( wire <= 0 || bytes <= 0 )
			return $"{messages.Sum( x => x.Count ):N0} messages, {DevToolsFormat.Bytes( bytes )}";

		// From what was received: sent wire counts every connection a message went to, its decoded size once.
		// Nothing saved when it's all messages too small to compress, like the overlay
		var receivedBytes = messages.Where( x => !x.Outbound ).Sum( x => x.Bytes );
		var receivedWire = rows.Where( x => x.Kind == Profiler.NetworkKind.Wire && !x.Outbound ).Sum( x => x.Bytes );
		var saved = receivedBytes > 0 && receivedWire > 0 ? (1 - receivedWire / (double)receivedBytes) * 100 : 0;
		return $"{messages.Sum( x => x.Count ):N0} messages, {DevToolsFormat.Bytes( bytes )} ({DevToolsFormat.Bytes( wire )} on the wire{(saved >= 0.5 ? $", {saved:0}% saved" : "")})";
	}

	void Fill( DevToolsTable table, Profiler.NetworkTotal[] rows )
	{
		var limit = _expanded ? LongRows : ShortRows;
		var top = rows.Length > 0 ? (double)rows[0].Bytes : 1;
		table.Begin();
		int row = 0;
		foreach ( var x in rows.Take( limit ) )
		{
			table.Row( $"row:{row++}", [x.Name, DevToolsTable.Note( Kind( x.Kind ) ), DevToolsTable.Number( $"{x.Count:N0}" ), DevToolsTable.Number( DevToolsFormat.Bytes( x.Bytes ) ), DevToolsTable.BarOf( x.Bytes / Math.Max( 1, top ) )],
				tooltip: $"{x.Name}\n{Kind( x.Kind )} · {x.Count:N0} × {DevToolsFormat.Bytes( (double)x.Bytes / Math.Max( 1, x.Count ) )} = {DevToolsFormat.Bytes( x.Bytes )}" );
		}
		if ( rows.Length > ShortRows )
		{
			var text = _expanded ? "Show fewer" : $"+ {rows.Length - limit:N0} more · {DevToolsFormat.Bytes( rows.Skip( limit ).Sum( x => x.Bytes ) )}";
			table.Row( "rollup", [text], () => { _expanded = !_expanded; Refresh(); }, rowClass: "group" );
		}
		table.End( "None" );
	}

	static string Kind( Profiler.NetworkKind kind ) => kind switch
	{
		Profiler.NetworkKind.Rpc => "RPC",
		Profiler.NetworkKind.SyncVar => "sync var",
		Profiler.NetworkKind.Wire => "wire",
		_ => "message",
	};
}
