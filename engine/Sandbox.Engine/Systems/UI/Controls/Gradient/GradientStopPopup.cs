using Sandbox.UI.Construct;
using Sandbox.Engine;
using System.Collections.Immutable;
using static Sandbox.Gradient;

namespace Sandbox.UI;

/// <summary>
/// Panel popup for editing a gradient's color and opacity stops.
/// </summary>
public sealed class GradientStopPopup : Popup
{
	/// <summary>
	/// Built-in gradients shown in the preset palette.
	/// </summary>
	public static IReadOnlyList<Gradient> DefaultPresets { get; } = ImmutableArray.Create<Gradient>(
		// Black to White
		new Gradient(
			new ColorFrame( 0, "#000000" ), // Black
			new ColorFrame( 1, "#FFFFFF" )  // White
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 1 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		// White to Black
		new Gradient(
			new ColorFrame( 0, "#FFFFFF" ), // White
			new ColorFrame( 1, "#000000" )  // Black
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 1 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		// Sunset Gradient
		new Gradient(
			new ColorFrame( 0, "#FF4500" ), // OrangeRed
			new ColorFrame( 0.5f, "#FFD700" ), // Gold
			new ColorFrame( 1, "#00008B" )  // DarkBlue
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 1 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		// Rainbow Gradient
		new Gradient(
			new ColorFrame( 0, "#FF0000" ), // Red
			new ColorFrame( 0.17f, "#FF7F00" ), // Orange
			new ColorFrame( 0.33f, "#FFFF00" ), // Yellow
			new ColorFrame( 0.5f, "#00FF00" ), // Green
			new ColorFrame( 0.67f, "#0000FF" ), // Blue
			new ColorFrame( 0.83f, "#4B0082" ), // Indigo
			new ColorFrame( 1, "#8B00FF" )  // Violet
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 1 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		// Fire
		new Gradient(
			new ColorFrame( 0, "#8B0000" ), // DarkRed
			new ColorFrame( 0.33f, "#FF0000" ), // Red
			new ColorFrame( 0.66f, "#FFA500" ), // Orange
			new ColorFrame( 1, "#FFFF00" )  // Yellow
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 1 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		new Gradient(
			new ColorFrame( 0, "#FFFFFF" ), // White
			new ColorFrame( 1, "#FFFFFF" )  // White
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 0 ) ).Add( new AlphaFrame( 1, 1 ) ) },

		new Gradient(
			new ColorFrame( 0, "#000000" ), // Black
			new ColorFrame( 1, "#000000" )  // Black
		)
		{ Alphas = ImmutableList<AlphaFrame>.Empty.Add( new AlphaFrame( 0, 0 ) ).Add( new AlphaFrame( 1, 1 ) ) }
	);

	readonly CookieContainer presetCookies;
	readonly List<SerializedObject> colors = new();
	readonly List<SerializedObject> alphas = new();
	readonly SerializedProperty property;
	readonly Panel fields;
	readonly Panel colorLane;
	readonly Panel alphaLane;
	readonly GradientSwatch ramp;
	readonly ButtonGroup blend;
	readonly Panel presets;
	Gradient shown;
	SerializedObject selected;
	bool opacity;
	List<SerializedObject> Stops => opacity ? alphas : colors;

	/// <summary>
	/// Edits a gradient property and stores saved presets in the supplied cookies or the current game's cookies.
	/// </summary>
	public GradientStopPopup( SerializedProperty property, CookieContainer presetCookies = null )
	{
		ArgumentNullException.ThrowIfNull( property );
		this.property = property;
		this.presetCookies = presetCookies ?? Game.Cookies;
		StyleSheet.Load( "/styles/base/gradientstops.scss" );
		AddClass( "gradient-popup" );
		CloseWhenParentIsHidden = true;
		AcceptsFocus = true;

		var editor = Add.Panel( "stop-editor" );
		var toolbar = editor.Add.Panel( "gradient-toolbar" );
		toolbar.Add.Label( "Interpolation", "caption" );
		blend = toolbar.AddChild<ButtonGroup>();
		blend.AddChild( new Button( "Linear" ) { Value = Gradient.BlendMode.Linear } );
		blend.AddChild( new Button( "Stepped" ) { Value = Gradient.BlendMode.Stepped } );
		blend.ValueChanged = value =>
		{
			if ( value is not Gradient.BlendMode mode || mode == shown.Blending ) return;
			shown.Blending = mode;
			WriteStops();
		};

		var track = editor.Add.Panel( "gradient-track" );
		alphaLane = AddLane( track, true );
		ramp = track.AddChild<GradientSwatch>();
		colorLane = AddLane( track, false );
		fields = editor.Add.Panel( "fields" );

		var library = Add.Panel( "preset-library" );
		var header = library.Add.Panel( "preset-header" );
		header.Add.Label( "Presets", "caption" );
		header.AddChild( new Button( null, "add", "save-preset", SaveCurrentPreset ) { Tooltip = "Save preset" } );
		presets = library.Add.Panel( "presets" );
		ShowPresets();
		ReadGradient();
	}

	void ShowPresets()
	{
		presets.DeleteChildren( true );
		var saved = presetCookies?.Get<List<Gradient>>( "GradientPresets", null ) ?? [];
		foreach ( var preset in DefaultPresets ) AddPreset( preset );
		for ( int i = 0; i < saved.Count; i++ )
		{
			var index = i;
			var tile = AddPreset( saved[i] );
			tile.AddEventListener( "onrightclick", e =>
			{
				e.StopPropagation();
				var menu = new Menu();
				menu.AddOption( "Replace with current gradient", "refresh", () => { saved[index] = shown; SavePresets( saved ); } );
				menu.AddOption( "Remove preset", "delete", () => { saved.RemoveAt( index ); SavePresets( saved ); } );
				menu.Closed += _ => menu.Delete( true );
				menu.Open( tile, Popup.PositionMode.UnderMouse );
			} );
		}
	}

	void SaveCurrentPreset()
	{
		var saved = presetCookies?.Get<List<Gradient>>( "GradientPresets", null ) ?? [];
		saved.Add( shown );
		SavePresets( saved );
	}

	Panel AddPreset( Gradient preset )
	{
		var tile = presets.Add.Panel( "preset" );
		tile.AddChild<GradientSwatch>().SetGradient( preset );
		tile.Tooltip = "Use preset";
		tile.AddEventListener( "onclick", () => property.SetValue( preset ) );
		return tile;
	}

	void SavePresets( List<Gradient> saved )
	{
		presetCookies?.Set( "GradientPresets", saved );
		ShowPresets();
	}

	Panel AddLane( Panel track, bool isOpacity )
	{
		var lane = track.Add.Panel( isOpacity ? "stop-lane opacity-lane" : "stop-lane color-lane" );
		lane.Tooltip = isOpacity ? "Click to add an opacity stop" : "Click to add a color stop";
		lane.AddEventListener( "onmousedown", e =>
		{
			if ( e is not MousePanelEvent { Button: "mouseleft" } || e.Target != lane ) return;
			opacity = isOpacity;
			AddStop( TrackPosition( lane ) );
			e.StopPropagation();
		} );
		return lane;
	}

	void ReadGradient()
	{
		shown = property.GetValue<Gradient>();
		blend.SelectedButton = blend.ChildrenOfType<Button>().FirstOrDefault( button => Equals( button.Value, shown.Blending ) );
		colors.Clear();
		alphas.Clear();
		foreach ( var frame in shown.Colors ?? [] ) colors.Add( GlobalContext.Current.TypeLibrary.GetSerializedObject( frame ) );
		foreach ( var frame in shown.Alphas ?? [] ) alphas.Add( GlobalContext.Current.TypeLibrary.GetSerializedObject( frame ) );
		ramp.SetGradient( shown );
		opacity = colors.Count == 0 && alphas.Count > 0;
		ShowStops( Stops.FirstOrDefault() );
	}

	void ShowStops( SerializedObject selection )
	{
		BuildMarkers( colorLane, colors );
		BuildMarkers( alphaLane, alphas );
		SelectStop( selection );
	}

	void BuildMarkers( Panel lane, List<SerializedObject> stops )
	{
		lane.DeleteChildren( true );

		foreach ( var stop in stops )
		{
			lane.AddChild( new StopMarker( this, stop, stops == alphas ) );
			stop.OnPropertyChanged = _ => WriteStops();
		}
	}

	void SelectStop( SerializedObject stop )
	{
		selected = stop;
		foreach ( var marker in colorLane.Children.Concat( alphaLane.Children ).OfType<StopMarker>() ) marker.Refresh();
		fields.DeleteChildren( true );

		if ( stop is null ) return;

		var field = fields.Add.Panel( "stop-field" );
		field.Add.Label( opacity ? "Opacity" : "Color", "caption" );
		var value = stop.GetProperty( "Value" );
		if ( opacity )
		{
			field.AddChild( new SliderControl( 0, 1, 0.01f )
			{
				Value = value.As.Float,
				NumberFormat = "0%",
				OnValueChanged = alpha => value.SetValue( alpha )
			} );
		}
		else
		{
			field.AddChild( new ColorControl { Property = value } );
		}

		fields.AddChild( new Button( null, "delete", "iconbutton stop-action", RemoveStop ) { Tooltip = "Delete selected stop" } );
	}

	static float TrackPosition( Panel lane ) => Math.Clamp( lane.MousePosition.x / Math.Max( 1f, lane.Box.Rect.Width ), 0f, 1f );

	void AddStop( float time )
	{
		// Sample the channels independently so adding a stop doesn't apply opacity twice.
		object frame = opacity
			? new Gradient.AlphaFrame( time, (shown with { Colors = [new( 0, Color.White )] }).Evaluate( time ).a )
			: new Gradient.ColorFrame( time, (shown with { Alphas = [] }).Evaluate( time ) );
		var stop = GlobalContext.Current.TypeLibrary.GetSerializedObject( frame );
		Stops.Add( stop );
		WriteStops();
		ShowStops( stop );
	}

	void RemoveStop()
	{
		var index = Stops.IndexOf( selected );
		Stops.RemoveAt( index );
		WriteStops();
		ShowStops( Stops.ElementAtOrDefault( Math.Max( 0, index - 1 ) ) );
	}

	void WriteStops()
	{
		var gradient = new Gradient { Blending = shown.Blending };
		foreach ( var frame in colors )
			gradient.AddColor( frame.GetProperty( "Time" ).As.Float, frame.GetProperty( "Value" ).GetValue<Color>() );
		foreach ( var frame in alphas )
			gradient.AddAlpha( frame.GetProperty( "Time" ).As.Float, frame.GetProperty( "Value" ).As.Float );
		shown = gradient;
		property.SetValue( gradient );
		ramp.SetGradient( shown );
		foreach ( var marker in colorLane.Children.Concat( alphaLane.Children ).OfType<StopMarker>() ) marker.Refresh();
	}

	sealed class StopMarker : Panel
	{
		readonly GradientStopPopup editor;
		readonly SerializedObject stop;
		readonly Panel chip;
		readonly bool isOpacity;
		float offset;

		internal StopMarker( GradientStopPopup editor, SerializedObject stop, bool isOpacity )
		{
			this.editor = editor;
			this.stop = stop;
			this.isOpacity = isOpacity;
			AddClass( "stop" );
			chip = Add.Panel( "chip" );
		}

		internal void Refresh()
		{
			var time = stop.GetProperty( "Time" ).As.Float;
			Style.Left = Length.Percent( time * 100 );
			SetClass( "selected", editor.selected == stop );
			var value = stop.GetProperty( "Value" );
			chip.Style.BackgroundColor = isOpacity ? (Color.White * value.As.Float).WithAlpha( 1 ) : value.GetValue<Color>();
			Tooltip = $"{(isOpacity ? "Opacity" : "Color")} stop at {time:P0}";
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" ) return;
			offset = stop.GetProperty( "Time" ).As.Float - TrackPosition( Parent );
			editor.opacity = isOpacity;
			editor.SelectStop( stop );
			e.StopPropagation();
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			if ( !HasActive ) return;
			stop.GetProperty( "Time" ).SetValue( Math.Clamp( TrackPosition( Parent ) + offset, 0f, 1f ) );
			e.StopPropagation();
		}
	}

	/// <summary>
	/// Update the popup after a change to its property elsewhere.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( property.IsValid && !shown.Equals( property.GetValue<Gradient>() ) ) ReadGradient();
	}

	/// <summary>
	/// Escape dismisses the stop editor.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" )
		{
			Delete();
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}
}
