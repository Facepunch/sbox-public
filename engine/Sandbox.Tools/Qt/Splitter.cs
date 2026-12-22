using System;
using System.Buffers.Binary;

namespace Editor
{
	/// <summary>
	/// Split frame, allows dragging to resize panels
	/// </summary>
	public class Splitter : Frame
	{
		internal Native.QSplitter _splitter;

		internal Splitter()
		{
		}

		public Splitter( Widget parent )
		{
			var widget = Native.QSplitter.CreateSplitter( parent?._widget ?? default );
			NativeInit( widget );
		}

		internal override void NativeInit( IntPtr ptr )
		{
			_splitter = ptr;

			base.NativeInit( ptr );
		}

		internal override void NativeShutdown()
		{
			_frame = default;

			base.NativeShutdown();
		}

		public void AddWidget( Widget w )
		{
			_splitter.addWidget( w._widget );
		}

		public bool IsHorizontal
		{
			get => _splitter.orientation() == Orientation.Horizontal;
			set => _splitter.setOrientation( Orientation.Horizontal );
		}

		public bool IsVertical
		{
			get => _splitter.orientation() == Orientation.Vertical;
			set => _splitter.setOrientation( Orientation.Vertical );
		}

		public bool OpaqueResize
		{
			get => _splitter.opaqueResize();
			set => _splitter.setOpaqueResize( value );
		}

		public int HandleWidth
		{
			get => _splitter.handleWidth();
			set => _splitter.setHandleWidth( value );
		}

		/// <summary>
		/// Save the splitter layout as Base64 for <see cref="RestoreState"/>.
		/// </summary>
		public string SaveState() => Convert.ToBase64String( _splitter.saveState() ?? [] );

		/// <summary>
		/// Restore a layout previously captured by <see cref="SaveState"/>.
		/// </summary>
		public void RestoreState( string state ) => _splitter.restoreState( DecodeLayoutState( state ) );

		/// <summary>
		/// Set the panes' sizes, in order: the sizes it lays them out by from then on, as dragging a handle sets them. A
		/// pane with a stretch factor takes its share of the space by its size; one without keeps its size.
		/// </summary>
		public void SetSizes( params int[] sizes )
		{
			// The saved state carries them: a QDataStream, big-endian, of a marker, a version, then a count and each size
			var state = _splitter.saveState();
			if ( state is null || state.Length < 12 ) return;

			var count = BinaryPrimitives.ReadInt32BigEndian( state.AsSpan( 8 ) );
			if ( count != sizes.Length || state.Length < 12 + count * 4 ) return;

			for ( int i = 0; i < count; i++ )
				BinaryPrimitives.WriteInt32BigEndian( state.AsSpan( 12 + i * 4 ), sizes[i] );

			_splitter.restoreState( state );
		}

		public void SetStretch( int cell, int stretch )
		{
			_splitter.setStretchFactor( cell, stretch );
		}

		public void SetCollapsible( int index, bool collapsible )
		{
			_splitter.setCollapsible( index, collapsible );
		}
	}
}
