// Run through sbox-cli run_csharp with Sandbox open, after compile_status succeeds.
// These checks use the loaded game controls and leave the scene unchanged.
var panels = new System.Collections.Generic.List<Sandbox.UI.Panel>();
var checks = new System.Collections.Generic.List<string>();

void Check( bool condition, string message )
{
	if ( !condition )
	{
		throw new Exception( message );
	}

	checks.Add( message );
}

Sandbox.UI.BaseControl Create( SerializedProperty property )
{
	var control = Sandbox.UI.BaseControl.CreateFor( property );
	if ( control is not null )
	{
		panels.Add( control );
	}

	return control;
}

try
{
	var value = "Inter";
	var font = Game.TypeLibrary.CreateProperty<string>( "Font", () => value, v => value = v, [new FontNameAttribute()] );
	var fontControl = Create( font );
	Check( fontControl is UIFontControl, "FontName selects the game's UIFontControl in the editor" );
	var dropdown = fontControl.Children.OfType<Sandbox.UI.DropDown>().Single();
	dropdown.ValueChanged( "Roboto" );
	Check( value == "Roboto", "Choosing a font writes the property" );
	value = "Poppins";
	fontControl.Tick();
	Check( dropdown.Value == "Poppins", "External font changes update the dropdown" );

	var readOnly = font.GetCustomizable();
	readOnly.SetIsEditable( false );
	Check( Create( readOnly ) is not UIFontControl, "Read-only fonts use the engine's read-only control" );

	var plain = Game.TypeLibrary.CreateProperty<string>( "Title", () => value, v => value = v );
	Check( Create( plain ).GetType() == typeof( Sandbox.UI.TextEntry ), "Plain strings use TextEntry" );
	var textArea = plain.GetCustomizable();
	textArea.AddAttribute( new TextAreaAttribute() );
	var textControl = Create( textArea );
	Check( textControl is Sandbox.UI.TextEntry { Multiline: true, IsWideMode: true }, "TextArea uses built-in multiline layout" );

	var vector = Vector3.Zero;
	var vectorProperty = Game.TypeLibrary.CreateProperty<Vector3>( "Position", () => vector, v => vector = v );
	Check( Create( vectorProperty ) is Sandbox.UI.VectorControl, "Vectors use the engine's registered VectorControl" );

	var gridProperty = plain.GetCustomizable();
	gridProperty.AddAttribute( new Sandbox.UI.ResourceSelectAttribute { Extension = "surface" } );
	var grid = Create( gridProperty );
	Check( grid is ResourceSelectControl { IsWideMode: true }, "Local resources select a full-width resource control" );
	var tick = typeof( Sandbox.UI.Panel ).GetMethod( "TickInternal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null );
	tick.Invoke( grid, null );
	Check( grid.Children.OfType<UIResourceGrid>().Count() == 1, "The local resource control renders its grid" );
	var popupProperty = plain.GetCustomizable();
	popupProperty.AddAttribute( new Sandbox.UI.ResourceSelectAttribute { Extension = "material", Popup = true } );
	Check( Create( popupProperty ) is ResourceSelectControl { IsWideMode: false }, "Popup resources select an inline resource control" );
	grid.Property = popupProperty;
	Check( !grid.IsWideMode, "Rebinding a resource grid to a popup resets its layout" );
	tick.Invoke( grid, null );
	Check( grid.Children.OfType<ResourcePickerButton>().Count() == 1, "Rebinding renders the popup picker" );

	var ropeProperty = plain.GetCustomizable();
	ropeProperty.AddAttribute( new Sandbox.UI.RopeMaterialsAttribute() );
	Check( Create( ropeProperty ) is RopeMaterialControl { IsWideMode: true }, "Rope materials select their registered full-width control" );

	var preview = new Sandbox.UI.RopeMaterialPreview();
	panels.Add( preview );
	var cell = preview.AddChild<Sandbox.UI.Panel>();
	preview.SetSwatches( [(cell, null, false)] );
	var line = preview.RenderScene.GetAllObjects( true ).Select( o => o.GetComponent<LineRenderer>( true ) ).Single( l => l is not null );
	Check( !line.Enabled, "A swatch without a material keeps its renderer disabled" );
	Check( line.Attributes.GetTexture( "BaseTexture" ) is null, "An unloaded swatch has no texture left over from a discarded scene line" );
	var enables = 0;
	line.OnComponentEnabled += () => enables++;
	var path = new Sandbox.UI.RopeMaterialsAttribute().Paths[0];
	preview.SetSwatches( [(cell, path, false)] );
	preview.SetSwatches( [(cell, path, false)] );
	Check( line.Enabled && enables == 1 && line.Texturing.Material.IsValid(), "A loaded swatch enables once and keeps its material across rebuilds" );

	var calls = 0;
	var action = new UIActionProperty( "Run", "play_arrow", () => calls++, 0 );
	var method = Create( action );
	Check( method is UIMethodControl { IncludeLabel: false }, "Button methods select a registered control without a separate label" );
	var button = method.Children.OfType<UIButton>().Single();
	// These panels are detached from the live UI, so dispatch the click synchronously.
	typeof( UIButton ).GetMethod( "OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic )
		.Invoke( button, [new Sandbox.UI.MousePanelEvent( "onclick", button, "mouseleft" )] );
	Check( calls == 1, "The registered method button invokes its action once" );
	var unmarkedMethod = plain.GetCustomizable();
	unmarkedMethod.SetIsMethod( true );
	Check( Create( unmarkedMethod ) is null, "Methods without Button have no editor" );

	var sheet = new UISheet
	{
		Target = new System.Collections.Generic.List<SerializedProperty> { font, vectorProperty, gridProperty, popupProperty, ropeProperty, textArea, action }
	};
	panels.Add( sheet );
	sheet.Rebuild();
	Check( sheet.Descendants.OfType<UIFontControl>().Count() == 1, "UISheet discovers the registered font control" );
	Check( sheet.Descendants.OfType<Sandbox.UI.VectorControl>().Count() == 1, "UISheet discovers the engine vector control" );
	Check( sheet.Descendants.OfType<UIMethodControl>().Count() == 1, "UISheet discovers the registered method control" );
	Check( sheet.Descendants.OfType<UISheetRow>().Count( row => row.HasClass( "wide" ) ) == 3, "UISheet respects resource, rope, and text-area width contracts" );
	return new { Passed = checks.Count, Checks = checks };
}
finally
{
	foreach ( var panel in panels )
	{
		panel.Delete( true );
	}
}
