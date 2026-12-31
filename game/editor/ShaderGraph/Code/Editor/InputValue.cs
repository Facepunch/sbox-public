using Sandbox;
using Sandbox.UI;
using System;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Keep idle sockets lightweight. Only the number being edited needs a text entry.</summary>
[StyleSheet.Inline( "shadergraph-input", """
	.shadergraph-input { height: 19px; min-width: 46px; margin-left: auto; gap: 2px; flex-shrink: 0; }
	.heading.primary > .shadergraph-input { height: 18px; margin: 0 3px 0 0; }
	.socket-row.output > .shadergraph-input { margin-left: 0; margin-right: auto; }
	.shadergraph-input > .value { min-width: 32px; max-width: 64px; flex-grow: 1; padding: 0 5px; border-radius: 3px;
		background-color: #1c1e22; cursor: ew-resize; pointer-events: all; text-align: center;
		align-items: center; font-size: 11px; white-space: nowrap; text-overflow: ellipsis; }
	.shadergraph-input > .value:hover { outline: 1px solid #82baff; }
	.shadergraph-input > .stepper { width: 64px; padding: 0; }
	.shadergraph-input .number { flex-grow: 1; height: 100%; align-items: center; text-align: center;
		pointer-events: all; cursor: ew-resize; white-space: nowrap; text-overflow: ellipsis; }
	.shadergraph-input .arrow { width: 14px; flex-shrink: 0; height: 100%; align-items: center; text-align: center;
		font-size: 15px; color: transparent; border-radius: 3px; pointer-events: all; cursor: pointer; }
	.shadergraph-input .stepper:hover > .arrow { color: #b6bdc9; }
	.shadergraph-input .stepper > .arrow:hover { color: white; background-color: #ffffff20; }
	.shadergraph-input .stepper > .arrow:active { background-color: #4776b4; }
	.shadergraph-input > .checkbox { margin-left: auto; height: 100%; pointer-events: all; }
	.shadergraph-input > .checkbox .checkmark { width: 16px; height: 16px; margin: 0; padding: 0; }
	.shadergraph-input > .checkbox:hover .checkmark { border-color: #82baff; }
	.shadergraph-input > .checkbox.mixed .checkmark { color: #bfc7c9; }
	.shadergraph-input > .swatch { min-width: 52px; cursor: pointer; }
	.shadergraph-input > .textentry { min-width: 0; min-height: 0; height: 100%; padding: 0 4px;
		border-radius: 3px; background-color: #171a1b; border: 1px solid #82baff; font-size: 11px; }
	.shadergraph-input > .textentry > .prefix-label { display: none; }
	""" )]
internal sealed class InputValue : Panel
{
	private readonly GraphPage page;
	private readonly GraphNumericField field;
	private readonly string valueName;
	private readonly NumberDrag[] parts;
	private readonly UI.Checkbox checkbox;
	private readonly bool stepped;
	private bool ShowArrows => !this.field.IsColor && this.field.DragStep > 0;
	internal bool NeedsRebuild => stepped != ShowArrows;

	internal InputValue( GraphPage page, GraphNumericField field, int component = -1, string label = null )
	{
		this.page = page;
		this.field = field;
		valueName = component < 0 ? field.Label : label;
		AddClass( "shadergraph-input" );

		if ( field.IsBoolean )
		{
			checkbox = AddChild<UI.Checkbox>();
			checkbox.ValueChanged = value => page.EditValue( null, field.Node, field.Input.Name, () => field.Set( [value ? 1 : 0] ) );
			Refresh();
			return;
		}

		// Vector constants already have a row per channel. A vector input shares a single row.
		parts = new NumberDrag[component >= 0 || field.IsColor ? 1 : field.Width];
		stepped = ShowArrows;
		for ( int i = 0; i < parts.Length; i++ )
		{
			var part = parts[i] = new NumberDrag( field, component < 0 ? i : component ) { Input = this };
			if ( !stepped )
			{
				AddChild( part ).AddClass( "value" );
				continue;
			}

			var row = AddChild<Panel>();
			row.AddClass( "value stepper" );
			row.AddChild( new StepArrow( part, -1 ) );
			row.AddChild( part ).AddClass( "number" );
			row.AddChild( new StepArrow( part, 1 ) );
		}
		Refresh();
	}

	private sealed class StepArrow : UI.IconPanel
	{
		private readonly NumberDrag part;
		public int Direction { get; }

		public StepArrow( NumberDrag part, int direction ) : base( direction < 0 ? "arrow_left" : "arrow_right", "arrow" )
		{
			ElementName = "iconpanel";
			this.part = part;
			Direction = direction;
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button == "mouseleft" ) e.StopPropagation();
		}

		protected override void OnDoubleClick( MousePanelEvent e ) => e.StopPropagation();

		protected override void OnClick( MousePanelEvent e )
		{
			e.StopPropagation();
			var input = part.Input;
			if ( input.BeginEdit( part ) is not {} property ) return;
			var value = property.As.Float + Direction * input.field.DragStep;
			if ( float.IsFinite( value ) ) property.As.Float = value;
		}
	}

	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		// Input rows stretch to the snapped edge after flex layout. Header and output values keep their own alignment.
		if ( field.Input != null ) rect.Position = rect.Position.WithX( Parent.Box.RectInner.Right - rect.Width );
	}

	internal void Refresh()
	{
		try
		{
			if ( field.Missing ) { ShowMessage( "Required" ); return; }
			Span<float> values = stackalloc float[field.Width];
			field.ReadValues( values );
			if ( checkbox != null )
			{
				checkbox.Tooltip = field.Input.Description;
				checkbox.SetCheckStateWithoutNotify( values[0] != 0 );
				return;
			}
			if ( field.IsColor )
			{
				parts[0].AddClass( "swatch" );
				parts[0].Style.BackgroundColor = new Color( values[0], values[1], values[2] );
				parts[0].Text = "";
				return;
			}
			foreach ( var part in parts ) part.ShowNumber( values[part.Axis] );
		}
		catch ( Exception e ) when ( e is GraphCompileException or InvalidOperationException )
		{
			ShowMessage( "Invalid" );
		}
	}

	private void ShowMessage( string message )
	{
		if ( checkbox != null )
		{
			checkbox.Tooltip = message;
			checkbox.SetCheckStateWithoutNotify( null );
			return;
		}
		parts[0].ShowMessage( message );
		parts[0].Style.BackgroundColor = null;
		for ( int i = 1; i < parts.Length; i++ ) parts[i].ShowMessage( "-" );
	}

	protected override void OnMouseOver( MousePanelEvent e )
	{
		try
		{
			if ( e.Target is StepArrow arrow )
			{
				Tooltip = $"{(arrow.Direction < 0 ? "Decrease" : "Increase")} by {GraphNumbers.FormatComponents( [field.DragStep] )}";
				return;
			}
			if ( e.Target is not NumberDrag part ) return;
			var help = field.Input?.Description;
			if ( field.Missing ) Tooltip = $"{valueName} requires a connection.\n{help}";
			else
			{
				Span<float> values = stackalloc float[field.Width];
				field.ReadValues( values );
				int axis = part.Axis;
				var name = parts.Length > 1 ? $"{valueName} ({"XYZW"[axis]})" : valueName;
				var shown = field.IsColor ? values : values.Slice( axis, 1 );
				var action = field.IsColor ? "Click to edit the color." : "Drag to adjust or click to type.";
				Tooltip = $"{name}  {GraphNumbers.FormatComponents( shown, separator: ", " )}\n{action}\n{help}".TrimEnd();
			}
		}
		catch ( Exception error ) when ( error is GraphCompileException or InvalidOperationException )
		{
			Tooltip = error.Message;
		}
		base.OnMouseOver( e );
	}

	internal SerializedProperty BeginEdit( NumberDrag part )
	{
		try
		{
			var property = page.ValueProperty( field, field.Input?.Name, this );
			if ( field.IsColor )
			{
				var popup = new GraphPopup( this, 302 );
				popup.Style.Overflow = OverflowMode.Scroll;
				popup.AddChild<UI.ColorPickerControl>().Property = property;
				return null;
			}

			if ( field.Width == 1 ) return property;
			return property.TryGetAsObject( out var vector ) ? vector.GetProperty( "xyzw"[part.Axis].ToString() ) : null;
		}
		catch ( GraphCompileException error )
		{
			var popup = new GraphPopup( this, 234 );
			popup.Style.Padding = 9;
			ShaderGraphWindow.AddReset( popup, page, field.Node, field.Input, error );
		}
		catch ( InvalidOperationException error )
		{
			page.Report( error );
		}
		return null;
	}

	internal void TypeNumber( NumberDrag part, SerializedProperty property )
	{
		// Replace only this channel. Keep its measured width so adjacent values stay put.
		var cell = stepped ? part.Parent : part;
		var entry = AddChild( new InlineNumber( page, cell ) { Property = property, NumberFormat = "R" } );
		entry.Style.Width = cell.Box.Rect.Width * ScaleFromScreen;
		SetChildIndex( entry, GetChildIndex( cell ) );
		cell.Style.Display = DisplayMode.None;
		entry.Text = GraphNumbers.FormatComponents( [property.As.Float] );
		entry.Focus();
	}

	private sealed class InlineNumber( GraphPage page, Panel cell ) : UI.NumberEntry
	{
		// The label creates its text block during its first layout.
		private bool selectAll = true;

		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			if ( !selectAll ) return;
			selectAll = false;
			CaretPosition = TextLength;
			Label.SetSelection( 0, TextLength );
		}

		public override void OnButtonTyped( ButtonEvent e )
		{
			if ( e.Button == "escape" ) page.CancelNumber( Parent );
			base.OnButtonTyped( e );
		}

		protected override void OnBlur( PanelEvent e )
		{
			base.OnBlur( e );
			cell.Style.Display = null;
			Delete( true );
		}
	}
}

/// <summary>Scrub a node value or an inspector prefix. A click without a drag selects the number for typing.</summary>
[StyleSheet.Inline( "shadergraph-number-drag", """
	.shadergraph-number-drag { position: absolute; top: 0; bottom: 0; left: 0; right: 0;
		pointer-events: all; cursor: ew-resize; }
	""" )]
internal sealed class NumberDrag : UI.Label
{
	private readonly GraphNumericField field;
	private readonly UI.NumberEntry entry;
	private SerializedProperty property;
	private float start, distance, previous = float.NaN;
	private bool dragging;

	internal int Axis { get; }
	internal InputValue Input { get; init; }

	internal NumberDrag( GraphNumericField field, int axis = 0, UI.NumberEntry entry = null )
	{
		this.field = field;
		this.entry = entry;
		Axis = axis;
		Selectable = false;
		RemoveClass( "label" );
	}

	internal void ShowMessage( string text )
	{
		previous = float.NaN;
		Text = text;
	}

	internal void ShowNumber( float value )
	{
		if ( GraphNumbers.SameBits( [previous], [value] ) ) return;
		Text = GraphNumbers.FormatComponents( [value], value == MathF.Truncate( value ) ? "G7" : "G3" );
		previous = value;
	}

	internal static void Bind( Panel control, GraphNumericField field )
	{
		foreach ( var entry in control.Descendants.Prepend( control ).OfType<UI.NumberEntry>() )
		{
			if ( entry.Property == null ) continue;
			if ( field.IsSlider ) ShaderGraphWindow.InitializeNumber( entry );
			// Without an explicit step the inspector already supports fine scrubbing.
			if ( field.DragStep <= 0 ) continue;
			var handle = new NumberDrag( field, entry: entry ) { Tooltip = "Drag to adjust the value or click to type." };
			handle.AddClass( "shadergraph-number-drag" );
			entry.PrefixLabel.AddChild( handle );
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		e.StopPropagation();
		entry?.Blur();
		property = entry?.Property ?? Input?.BeginEdit( this );
		if ( property == null ) return;

		start = property.As.Float;
		distance = 0;
		dragging = false;
		SetMouseCapture( true );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !HasMouseCapture ) return;
		e.StopPropagation();

		// Capture pins the cursor. Use screen deltas so zoom never changes the scrub speed.
		distance += e.MouseDelta.x * ScaleFromScreen;
		if ( !dragging && Math.Abs( distance ) < 2 ) return;
		dragging = true;
		var step = field.DragStep;
		var delta = step > 0 ? MathF.Round( distance / 4, MidpointRounding.AwayFromZero ) * step : distance * 0.01f;
		var value = start + delta;
		if ( float.IsFinite( value ) ) property.As.Float = value;
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( !HasMouseCapture || e.Button != "mouseleft" ) return;
		e.StopPropagation();
		SetMouseCapture( false );
		if ( !dragging )
		{
			if ( Input != null ) Input.TypeNumber( this, property );
			else
			{
				entry.Focus();
				entry.CaretPosition = entry.TextLength;
				entry.Children.OfType<UI.Label>().FirstOrDefault( x => x.HasClass( "content-label" ) )?.SetSelection( 0, entry.TextLength );
			}
		}
		property = null;
	}
}
