using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Edit a constant or an unconnected input. Only create the native control when opened.</summary>
[StyleSheet.Inline( "shadergraph-input", """
	.shadergraph-input { height: 19px; min-width: 34px; flex-shrink: 1; margin-left: auto;
		padding: 0 6px; border-radius: 3px; background-color: #1c1e22; cursor: pointer; pointer-events: all;
		text-align: center; align-items: center; border: 1px solid transparent;
		font-size: 11px; white-space: nowrap; text-overflow: ellipsis; }
	.graph-node > .socket-row > .shadergraph-input { min-width: 46px; flex-shrink: 0; }
	.heading.primary > .shadergraph-input { flex-shrink: 0; margin: 0 3px 0 0; }
	.socket-row.output > .shadergraph-input { margin-left: 0; margin-right: auto; }
	.shadergraph-input:hover { border-color: #82baff; }
	""" )]
internal sealed class InputValue : UI.Label
{
	private readonly GraphPage page;
	private readonly GraphNumericField field;
	private readonly int component;
	private readonly string valueName;
	private float previous = float.NaN;

	internal InputValue( GraphPage page, GraphNumericField field, int component = -1, string label = null )
	{
		this.page = page;
		this.field = field;
		this.component = component;
		valueName = component < 0 ? field.Label : label;
		Selectable = false;
		RemoveClass( "label" );
		AddClass( "shadergraph-input" );
		Refresh();
	}

	internal void Refresh()
	{
		try
		{
			// A vector drag usually changes one channel. Leave the other labels untouched.
			if ( component >= 0 )
			{
				float value = field.Node.Constant( field.Width )[component];
				if ( !GraphNumbers.SameBits( [previous], [value] ) )
					Text = GraphNumbers.FormatComponents( [value], "G3" );
				previous = value;
				return;
			}

			if ( field.Missing ) { ShowText( "Required" ); return; }
			Span<float> values = stackalloc float[field.Width];
			field.ReadValues( values );
			if ( field.IsColor )
			{
				Style.BackgroundColor = new Color( values[0], values[1], values[2] );
				Style.Width = 52;
				Text = "";
			}
			else ShowText( GraphNumbers.FormatComponents( values, "G3", ", " ) );
		}
		catch ( Exception e ) when ( e is GraphCompileException or InvalidOperationException )
		{
			previous = float.NaN;
			ShowText( "Invalid" );
		}

		void ShowText( string message )
		{
			// A control change or undo can replace a swatch with a numeric or missing value.
			if ( Style.Width.HasValue )
			{
				Style.BackgroundColor = null;
				Style.Width = null;
			}
			Text = message;
		}
	}

	// The card rounds to three significant digits. Only format full precision on hover.
	protected override void OnMouseOver( MousePanelEvent e )
	{
		var help = field.Input?.Description ?? "Click to edit.";
		try
		{
			if ( field.Missing ) Tooltip = $"{valueName} requires a connection.\n{help}";
			else
			{
				Span<float> values = stackalloc float[field.Width];
				field.ReadValues( values );
				var shown = component < 0 ? values : values.Slice( component, 1 );
				Tooltip = $"{valueName}  {GraphNumbers.FormatComponents( shown, separator: ", " )}\n{help}";
			}
		}
		catch ( Exception error ) when ( error is GraphCompileException or InvalidOperationException )
		{
			Tooltip = error.Message;
		}
		base.OnMouseOver( e );
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button == "mouseleft" ) e.StopPropagation();
		else base.OnMouseDown( e );
	}

	protected override void OnClick( MousePanelEvent e )
	{
		e.StopPropagation();
		page.Run( Open );
	}

	internal void Open()
	{
		int width = component >= 0 ? 1 : field.Width;
		var popup = new GraphPopup( this, field.IsColor ? 302 : field.IsSlider ? 278 : Math.Max( 162, width * 86 + 20 ), embedded: !field.IsColor );
		Panel control;
		try
		{
			var property = page.ValueProperty( field, field.Input?.Name, popup );
			if ( field.IsColor )
			{
				// The canvas already shows a swatch. Open the picker directly on the first click.
				popup.Style.Overflow = OverflowMode.Scroll;
				popup.AddChild<UI.ColorPickerControl>().Property = property;
				return;
			}
			if ( field.IsSlider ) control = new ParameterSliders( field, property, component );
			else
			{
				if ( component >= 0 && property.TryGetAsObject( out var vector ) )
					property = vector.GetProperty( "xyzw"[component].ToString() );
				control = BaseControl.CreateFor( property );
			}
		}
		catch ( GraphCompileException error )
		{
			popup.Style.Width = 234;
			popup.Style.Padding = 9;
			ShaderGraphWindow.AddReset( popup, page, field.Node, field.Input, error );
			return;
		}
		popup.Style.Padding = 9;
		var title = Ancestors.OfType<Editor.Graphs.NodePanel>().FirstOrDefault()?.Title.Text;
		popup.Add.Label( valueName, "caption" ).Tooltip = string.IsNullOrEmpty( title ) ? valueName : $"{title} / {valueName}";
		control.Style.FlexBasis = Length.Auto;
		control.Style.MinHeight = 24;
		popup.AddChild( control );
		NumberDrag.Bind( control, field, popup: true );
	}
}

/// <summary>
/// Scrub anywhere on an unfocused popup number, or on its prefix in Properties.
/// Use absolute drag distance because an embedded popup doesn't own OS focus.
/// </summary>
[StyleSheet.Inline( "shadergraph-number-drag", """
	.shadergraph-number-drag { position: absolute; top: 0; bottom: 0; left: 0; right: 0;
		pointer-events: all; cursor: ew-resize; }
	NumberEntry:focus > .shadergraph-number-drag { right: auto; width: 28px; }
	""" )]
internal sealed class NumberDrag( UI.NumberEntry entry, GraphNumericField field ) : Panel
{
	private float start, origin;
	private bool pressed, dragging;

	internal static void Bind( Panel control, GraphNumericField field, bool popup = false )
	{
		foreach ( var entry in control.Descendants.Prepend( control ).OfType<UI.NumberEntry>() )
		{
			if ( entry.Property == null ) continue;
			if ( popup || field.IsSlider ) ShaderGraphWindow.InitializeNumber( entry );
			var handle = new NumberDrag( entry, field ) { Tooltip = "Drag to adjust the value or click to type." };
			handle.AddClass( "shadergraph-number-drag" );
			Panel target = popup ? entry : entry.PrefixLabel;
			target.AddChild( handle );
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		// With no explicit step, keep the inspector's native fine-scrub gesture.
		if ( Parent == entry.PrefixLabel && field.DragStep <= 0 ) return;
		entry.Blur();
		start = entry.Property.As.Float;
		origin = MousePosition.x;
		pressed = true;
		dragging = false;
		e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !pressed || !HasActive ) return;
		e.StopPropagation();
		Adjust();
	}

	private void Adjust()
	{
		var distance = (MousePosition.x - origin) * ScaleFromScreen;
		if ( !dragging && Math.Abs( distance ) < 2 ) return;
		dragging = true;
		// The first step should be reachable just past the two-pixel drag threshold.
		var step = field.DragStep;
		var delta = step > 0 ? MathF.Round( distance / 4, MidpointRounding.AwayFromZero ) * step : distance * 0.01f;
		var value = start + delta;
		if ( float.IsFinite( value ) ) entry.Property.As.Float = value;
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( !pressed || e.Button != "mouseleft" ) return;
		pressed = false;
		e.StopPropagation();
		Adjust();
		if ( dragging ) return;
		entry.Focus();
		entry.CaretPosition = entry.TextLength;
		entry.Children.OfType<UI.Label>().FirstOrDefault( x => x.HasClass( "content-label" ) )?.SetSelection( 0, entry.TextLength );
	}
}
