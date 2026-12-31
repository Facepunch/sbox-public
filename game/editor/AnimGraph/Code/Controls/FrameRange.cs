using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class EventFramesAttribute( int count ) : Attribute
{
	public int Count => count;
}

[CustomEditor( typeof( Vector2 ), NamedEditor = "animgraph.frame-range" )]
sealed class FrameRange : BaseControl
{
	private readonly UI.NumberEntry _start, _end;
	private readonly UI.Button _reset;
	private readonly UI.Label _summary;
	private readonly RangeBar _bar;
	private ClipDocument _document;
	private int _eventFrameCount;
	private int Frames => _document?.SourceFrameCount ?? _eventFrameCount;
	private Vector2 Range => Property.GetValue<Vector2>();
	private (int Count, int? Start, int? End) _last = (-1, null, null);

	public FrameRange()
	{
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexGrow = 1;
		var row = Add.Panel();
		row.Style.AlignItems = Align.Center;
		_start = Entry( true );
		_bar = row.AddChild( new RangeBar( this ) );
		_end = Entry( false );
		_reset = row.AddChild( new UI.Button( "", "restart_alt", ResetRange ) );
		_reset.Tooltip = "Use the full take";
		_summary = Add.Label();

		UI.NumberEntry Entry( bool start )
		{
			var input = row.AddChild( new UI.NumberEntry { WholeNumbers = true, MinValue = 0 } );
			input.Style.Width = 62;
			input.AddEventListener( "onblur", () =>
			{
				var range = Range;
				if ( int.TryParse( input.Text, out var frame ) )
				{
					var value = start ? new Vector2( Math.Min( frame, range.y ), range.y ) : new Vector2( range.x, frame );
					if ( value != range )
					{
						Property.Parent.NoteStartEdit( Property );
						Property.SetValue( value );
						Property.Parent.NoteFinishEdit( Property );
					}
				}
				_last.Count = -1;
			} );
			return input;
		}
	}

	public override void Rebuild()
	{
		if ( Property.TryGetAttribute<EventFramesAttribute>( out var frames ) )
		{
			_eventFrameCount = frames.Count;
			_reset.Style.Display = DisplayMode.None;
		}
		else _document = Property.Parent.Targets.OfType<ClipDocument>().First();
	}

	public override void Tick()
	{
		base.Tick();
		var frames = Frames;
		var range = Range;
		var state = _document == null ? (frames, (int?)range.x, (int?)range.y) : (frames, _document.StartFrame, _document.EndFrame);
		if ( _last == state ) return;
		_last = state;
		var valid = frames > 0 && range.x >= 0 && range.y < frames && range.x <= range.y;
		if ( !_start.HasFocus ) _start.Text = range.x.ToString();
		if ( !_end.HasFocus ) _end.Text = range.y.ToString();
		_reset.Disabled = _document != null && !_document.StartFrame.HasValue && !_document.EndFrame.HasValue;
		_summary.Style.FontColor = valid ? GraphColors.Muted : GraphColors.Yellow;
		_summary.Text = !valid ? $"Range outside this take's {frames:N0} frames. Adjust or reset to the full take."
			: _reset.Disabled ? $"Full take - {frames:N0} frames" : $"{range.y - range.x + 1:N0} of {frames:N0} frames selected";
	}

	private void ResetRange()
	{
		Property.Parent.NoteStartEdit( Property );
		_document.StartFrame = _document.EndFrame = null;
		Property.Parent.NoteChanged( Property );
		Property.Parent.NoteFinishEdit( Property );
	}

	private sealed class RangeBar : Panel
	{
		private readonly FrameRange _owner;
		private Vector2 _initial;
		private float _origin;
		private int _handle;
		private int Last => _owner.Frames - 1;
		private float Frame => Math.Clamp( MousePosition.x / Math.Max( 1, Box.Rect.Width ), 0, 1 ) * Last;

		public RangeBar( FrameRange owner )
		{
			_owner = owner;
			Style.FlexGrow = 1;
			Style.Height = 24;
			Style.PointerEvents = PointerEvents.All;
			Style.Cursor = "ew-resize";
			Tooltip = "Drag the ends to trim, or drag between them to move the range";
		}

		public override void OnDraw( Painter painter )
		{
			if ( Last <= 0 ) return;
			var size = Box.Rect.Size;
			var y = size.y * 0.5f;
			var ends = _owner.Range.Clamp( 0, Last ) * (size.x / Last);
			painter.Fill = GraphColors.Panel;
			painter.Rect( new Rect( 0, y - 3, size.x, 6 ) );
			painter.Fill = GraphColors.Primary;
			painter.Rect( new Rect( ends.x, y - 3, ends.y - ends.x, 6 ) );
			painter.Rect( new Rect( ends.x - 3, y - 8, 6, 16 ), 2 );
			painter.Rect( new Rect( ends.y - 3, y - 8, 6, 16 ), 2 );
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" || Last <= 0 ) return;
			_origin = Frame;
			_initial = _owner.Range;
			_initial.x = Math.Clamp( _initial.x, 0, Last );
			_initial.y = Math.Clamp( _initial.y, _initial.x, Last );
			var margin = 6 * ScaleToScreen * Last / Math.Max( 1, Box.Rect.Width );
			_handle = _origin > _initial.x + margin && _origin < _initial.y - margin ? 0
				: _origin < (_initial.x + _initial.y) * 0.5f ? -1 : 1;
			SetMouseCapture( true );
			_owner.Property.Parent.NoteStartEdit( _owner.Property );
			OnMouseMove( e );
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			if ( !HasMouseCapture || Last <= 0 ) return;
			var value = _handle switch
			{
				-1 => new Vector2( Math.Min( Frame, _initial.y ), _initial.y ),
				1 => new Vector2( _initial.x, Math.Max( Frame, _initial.x ) ),
				_ => _initial + Math.Clamp( Frame - _origin, -_initial.x, Last - _initial.y )
			};
			_owner.Property.SetValue( value );
		}

		protected override void OnMouseUp( MousePanelEvent e )
		{
			if ( !HasMouseCapture ) return;
			SetMouseCapture( false );
			_owner.Property.Parent.NoteFinishEdit( _owner.Property );
		}
	}
}
