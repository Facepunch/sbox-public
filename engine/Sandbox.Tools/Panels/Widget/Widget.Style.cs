using System;

namespace Editor;

public partial class Widget
{
	/// <summary>
	/// The sheet every widget has.
	/// </summary>
	static WidgetStyleSheet _applicationSheet;

	WidgetStyleSheet _sheet;
	FileWatch _styleWatch;
	WidgetStyle _style;
	Dictionary<(string, StyleState), WidgetStyle> _partStyles;
	StyleState _styledState;

	// It has been shown, so what a stylesheet says about its size counts
	bool _polished;

	bool _styledMinX, _styledMinY, _styledMaxX, _styledMaxY;

	/// <summary>
	/// Directly set CSS style sheet(s) for this widget. Same format as a .css file.
	/// </summary>
	/// <param name="sheet"></param>
	public void SetStyles( string sheet )
	{
		_sheet = string.IsNullOrWhiteSpace( sheet ) ? null : WidgetStyleSheet.Parse( sheet );
		RefreshStyle();
	}

	/// <summary>
	/// Set a file to load CSS for this widget from.
	/// </summary>
	public void SetStylesheetFile( string filename )
	{
		_styleWatch?.Dispose();

		_styleWatch = FileSystem.Mounted.Watch( filename );
		_styleWatch.OnChanges += ( x ) => LoadStylesheetFile( filename );

		LoadStylesheetFile( filename );
	}

	internal void LoadStylesheetFile( string filename ) => SetStyles( FileSystem.Mounted.ReadAllText( filename ) );

	/// <summary>
	/// Set the sheet every widget has.
	/// </summary>
	internal static void SetApplicationStyles( string sheet )
	{
		_applicationSheet = WidgetStyleSheet.Parse( sheet );
		WidgetHost.RefreshStyles();
	}

	[EditorEvent.Hotload]
	internal static void ForgetStyleTypes()
	{
		WidgetTypeNames.Clear();
		_applicationSheet?.ForgetTypes();
	}

	private protected override void OnPropertySet() => RefreshStyle();

	/// <summary>
	/// What stylesheets say about this widget as it is now.
	/// </summary>
	internal WidgetStyle ComputedStyle
	{
		get
		{
			if ( _style is null )
			{
				_styledState = StyleState;
				_style = ComputeStyle( null, StyleState.None );
			}

			return _style;
		}
	}

	/// <summary>
	/// What stylesheets say about a part of this widget, such as a scroll bar's "handle".
	/// </summary>
	internal WidgetStyle PartStyle( string part, StyleState state )
	{
		_partStyles ??= new();
		if ( !_partStyles.TryGetValue( (part, state), out var style ) )
			_partStyles[(part, state)] = style = ComputeStyle( part, state );

		return style;
	}

	/// <summary>
	/// What this widget is doing, as far as stylesheets care.
	/// </summary>
	internal virtual StyleState StyleState
	{
		get
		{
			var state = StyleState.None;
			var enabled = Enabled;

			state |= enabled ? StyleState.Enabled : StyleState.Disabled;
			if ( IsUnderMouse && enabled ) state |= StyleState.Hover;
			if ( IsPressed ) state |= StyleState.Pressed;
			if ( IsFocused ) state |= StyleState.Focus;
			if ( ReadOnly ) state |= StyleState.ReadOnly;
			if ( IsActiveWindow ) state |= StyleState.Active;
			return state;
		}
	}

	WidgetStyle ComputeStyle( string part, StyleState partState )
	{
		WidgetStyle style = null;

		// The closer a sheet is to the widget, the more it counts, whatever it selects
		Apply( _applicationSheet, part, partState, ref style );
		ApplyAncestorSheets( this, part, partState, ref style );

		return style ?? WidgetStyle.Empty;
	}

	void ApplyAncestorSheets( Widget from, string part, StyleState partState, ref WidgetStyle style )
	{
		if ( from._parent is { } parent ) ApplyAncestorSheets( parent, part, partState, ref style );
		Apply( from._sheet, part, partState, ref style );
	}

	static readonly List<StyleRule> _matches = new();

	static readonly Comparer<StyleRule> _bySpecificity = Comparer<StyleRule>.Create( static ( a, b ) => a.Selector.Specificity != b.Selector.Specificity
		? a.Selector.Specificity.CompareTo( b.Selector.Specificity )
		: a.Order.CompareTo( b.Order ) );

	void Apply( WidgetStyleSheet sheet, string part, StyleState partState, ref WidgetStyle style )
	{
		if ( sheet is null ) return;

		// Applying a rule can warn, and the console styles widgets of its own to show that: they go after these
		var start = _matches.Count;
		foreach ( var rule in sheet.RulesFor( GetType() ) )
		{
			if ( rule.Selector.Matches( this, part, partState ) ) _matches.Add( rule );
		}

		var count = _matches.Count - start;
		if ( count == 0 ) return;

		_matches.Sort( start, count, _bySpecificity );

		style ??= new WidgetStyle();
		for ( var i = start; i < start + count; i++ ) _matches[i].Declarations.Apply( style );

		_matches.RemoveRange( start, count );
	}

	/// <summary>
	/// Which rules match this or anything in it may have changed.
	/// </summary>
	internal void RefreshStyle()
	{
		if ( !IsValid ) return;

		ForgetStyle();
		if ( _polished ) ApplyStyleLimits();

		foreach ( var child in _children )
			child.RefreshStyle();
	}

	void ForgetStyle()
	{
		_style = null;
		_partStyles?.Clear();
		OnStyleChanged();
		Update();
	}

	/// <summary>
	/// It looks different now, and may want to be another size.
	/// </summary>
	private protected virtual void OnStyleChanged() { }

	/// <summary>
	/// It started or stopped being hovered, focused or pressed.
	/// </summary>
	internal void RefreshStyleState()
	{
		if ( !IsValid || (_style is null && _partStyles is null) ) return;

		var state = StyleState;
		if ( _styledState == state && _style is not null ) return;
		_styledState = state;
		Update();

		if ( UsesAncestorStates() )
		{
			RefreshStyle();
			return;
		}

		_style = null;
		_partStyles?.Clear();
		if ( _polished ) ApplyStyleLimits();
	}

	bool UsesAncestorStates()
	{
		if ( _children.Count == 0 ) return false;
		if ( _applicationSheet?.AncestorStatesMatter( GetType() ) == true ) return true;

		for ( var widget = this; widget is not null; widget = widget._parent )
		{
			if ( widget._sheet?.AncestorStatesMatter( GetType() ) == true ) return true;
		}

		return false;
	}

	/// <summary>
	/// About to be shown: take on the sizes its stylesheets ask for, and those of everything in it, before it's measured.
	/// </summary>
	private protected void Polish()
	{
		if ( !_polished )
		{
			_polished = true;
			ForgetStyle();
			ApplyStyleLimits();
		}

		foreach ( var child in _children )
		{
			if ( child.IsValid && !child.IsWindow ) child.Polish();
		}
	}

	/// <summary>
	/// What a stylesheet says about the size is the contents', without the padding and border.
	/// </summary>
	void ApplyStyleLimits()
	{
		var style = ComputedStyle;
		var box = (LayoutSize)style.BoxSize;

		var min = _minSize;
		var max = _maxSize;

		if ( style.MinWidth is { } minWidth )
		{
			min = min with { Width = Math.Max( LayoutSize.ToUnit( MathF.Max( minWidth, style.Width ?? 0 ) ) + box.Width, 0 ) };
			_explicitMinX = _styledMinX = true;
		}
		else if ( _styledMinX )
		{
			min = min with { Width = 0 };
			_explicitMinX = _styledMinX = false;
		}

		if ( style.MinHeight is { } minHeight )
		{
			min = min with { Height = Math.Max( LayoutSize.ToUnit( MathF.Max( minHeight, style.Height ?? 0 ) ) + box.Height, 0 ) };
			_explicitMinY = _styledMinY = true;
		}
		else if ( _styledMinY )
		{
			min = min with { Height = 0 };
			_explicitMinY = _styledMinY = false;
		}

		if ( style.MaxWidth is { } maxWidth )
		{
			max = max with { Width = Math.Max( LayoutSize.ToUnit( MathF.Min( maxWidth, style.Width ?? maxWidth ) ) + box.Width, 0 ) };
			_styledMaxX = true;
		}
		else if ( _styledMaxX )
		{
			max = max with { Width = LayoutSize.WidgetUnlimited };
			_styledMaxX = false;
		}

		if ( style.MaxHeight is { } maxHeight )
		{
			max = max with { Height = Math.Max( LayoutSize.ToUnit( MathF.Min( maxHeight, style.Height ?? maxHeight ) ) + box.Height, 0 ) };
			_styledMaxY = true;
		}
		else if ( _styledMaxY )
		{
			max = max with { Height = LayoutSize.WidgetUnlimited };
			_styledMaxY = false;
		}

		// The largest first, so growing to the smallest isn't stopped by what it was
		ApplyMaxSize( max );
		ApplyMinSize( min );
	}
}
