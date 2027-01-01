using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	private void PreviewSettings( Panel anchor )
	{
		if ( Current is not {} page ) return;
		var popup = new GraphPopup( anchor, 324, alignRight: true );
		var form = popup.AddChild<UI.Form>();
		form.Style.PaddingLeft = 14;
		form.Style.PaddingRight = 14;
		form.Style.PaddingBottom = 10;
		form.AddHeader( "Playback", "schedule" );
		foreach ( var property in EditorTypeLibrary.GetSerializedObject( page.Preview.Playback ) )
			if ( property.HasAttribute<PropertyAttribute>() ) AddRow( form, property );
		if ( page.Document.Domain == NodeDomain.Sky ) return;
		form.AddHeader( "Preview scene", "tune" );
		foreach ( var property in EditorTypeLibrary.GetSerializedObject( page.Preview.SceneSettings ) )
		{
			if ( !property.HasAttribute<PropertyAttribute>() ) continue;
			if ( property.Name == nameof( PreviewSceneSettings.RenderBackfaces ) &&
				(!page.Document.HasSurfaceSettings || page.Document.RenderFace != RenderFace.Dynamic) ) continue;
			property.OnPreChange += _ => page.Document.History.Begin( "Change " + property.DisplayName, page.Level, layoutOnly: true );
			property.OnChanged += _ => page.Commit();
			AddRow( form, property );
		}
	}

	private static void AddDescription( UI.Form form, Func<string> read, Action<string> write, string help, int height = 64 )
	{
		var text = (UI.TextEntry)AddRow( form, EditorTypeLibrary.CreateProperty( "Description", read, write, [new DescriptionAttribute( help )] ) );
		text.Multiline = true;
		text.Style.Height = height;
	}

	internal static BaseControl AddRow( UI.Form form, SerializedProperty property, bool compact = false, GraphNumericField field = null )
	{
		BaseControl control = property switch
		{
			_ when property.HasAttribute<ImageAssetPathAttribute>() => new TextureField( property ),
			_ when property.PropertyType == typeof( string ) => new InspectorText { Property = property },
			_ when property.PropertyType.IsEnum => new UI.EnumControl { ButtonGroupOptionCount = compact ? 2 : null, Property = property },
			_ => BaseControl.CreateFor( property )
		};
		if ( control is UI.TextEntry )
		{
			control.Style.FlexGrow = 1;
			control.Style.MinWidth = 0;
		}
		if ( control is UI.NumberEntry number ) InitializeNumber( number );
		if ( control is UI.VectorControl )
		{
			// Wrap at component boundaries when the dock gets too narrow for a single row.
			control.StyleSheet.AddInline( """
				.form VectorControl { flex-wrap: wrap; gap: 4px; }
				.form VectorControl NumberEntry { flex-basis: 74px; font-size: 11px; }
				.form VectorControl NumberEntry > .prefix-label { width: 18px; margin-right: 4px; }
				""", "shadergraph-vector" );
			foreach ( var entry in control.Children.OfType<UI.NumberEntry>() )
				if ( entry.Property != null ) InitializeNumber( entry );
		}
		AddField( form, property.DisplayName, control, panel => GraphTooltip.Property( panel, property, field ) );
		return control;
	}

	// Attach to the row so the label and the control share the same help. Child buttons can still explain their own actions.
	private static void AddField( UI.Form form, string name, Panel control, Action<Panel> tooltip )
	{
		form.AddRow( name, control );
		form.Children.Last().OnTooltip = tooltip;
	}

	// Preserve small increments and populate the control before the first paint.
	internal static void InitializeNumber( UI.NumberEntry entry )
	{
		if ( !entry.WholeNumbers ) entry.NumberFormat = "G7";
		entry.Value = entry.Property.As.String;
	}

	// These are explicit, undoable edits. Merely opening an older graph must preserve damaged data.
	private static void Repairs( UI.Form form, GraphPage page, GraphNode node )
	{
		var document = page.Document;
		if ( node.SupportsMaterialSettings && node.MaterialSettingsError is {} material )
			Repair( "Repair material settings", material, () => document.RepairMaterialSettings( node ) );
		if ( node.Kind == "SubgraphNode" && node.OverrideError is {} overrides )
			Repair( "Restore function defaults", overrides, () => document.RepairFunctionOverrides( node ) );

		if ( node.Inputs.Count == 0 ) return;
		foreach ( var warning in document.UnusedWires( node ) )
			Disconnect( warning.Socket, warning.Message );

		if ( document.Describe( node ) is not {} type ) return;
		foreach ( var port in type.Inputs )
		{
			if ( document.BrokenSource( node, port ) is not {} reason ) continue;
			var row = Disconnect( port, reason );
			var source = node.Source( port ).Value.Node;
			UI.Menu menu = null;
			foreach ( var choice in document.ReplacementOutputs( node, port ) )
			{
				menu ??= new UI.Menu();
				menu.AddOption( choice.Label, () => page.Run( () => page.Edit( "Reconnect " + port,
					() => document.Connect( node.Id, port, source, choice.Port ) ) ) );
			}
			if ( menu != null ) row.AddMenu( "Reconnect", "link", menu ).Tooltip = "Choose a compatible output from the original source.";
		}

		UI.Toolbar Disconnect( string port, string reason ) =>
			Repair( "Disconnect " + port, reason, () => document.Connect( node.Id, port, null, null ), "link_off" );

		UI.Toolbar Repair( string title, string reason, Action fix, string icon = "build" )
		{
			var row = form.AddChild<UI.Toolbar>();
			row.AddButton( title, icon, () => page.Run( () => page.Edit( title, fix ) ) ).Tooltip = reason;
			return row;
		}
	}

	internal static void AddReset( Panel parent, GraphPage page, GraphNode node, ShaderInput input, GraphCompileException error )
	{
		var port = input?.Name ?? (node.Kind == "ColorRamp" ? "Gradient" : null);
		var title = "Reset " + (input?.Label ?? port ?? "Value");
		var row = parent.AddChild<UI.Toolbar>();
		row.AddButton( title, "restart_alt", () => page.Run( () =>
		{
			page.Edit( title, () => page.Document.RepairValue( node, input ), node.Id, port );
			if ( parent is GraphPopup popup ) popup.Delete();
		} ) ).Tooltip = error.Message;
	}

	// Like the canvas, the inspector belongs to one document. Switching tabs preserves
	// its controls and scroll position. Hidden inspectors wait for the next activation.
	internal sealed class InspectorPanel : Panel
	{
		private readonly GraphPage page;
		private UI.Form details, surface;
		private Panel blendRow;

		internal NodeHeading Heading => details?.Children.OfType<NodeHeading>().FirstOrDefault();
		internal InspectorText PendingText { get; set; }

		public InspectorPanel( GraphPage page )
		{
			this.page = page;
			Style.FlexDirection = FlexDirection.Column;
			Style.FlexGrow = 1;
			Style.MinHeight = 0;
			Style.Overflow = OverflowMode.Scroll;
			Style.PaddingLeft = Style.PaddingRight = 14;
			Style.PaddingBottom = 12;
		}

		internal void Show( Panel dock )
		{
			Parent = dock;
			if ( dock.IsVisible && details == null ) Refresh();
		}

		protected override void OnVisibilityChanged()
		{
			if ( IsVisible && details == null ) Refresh();
		}

		// An edit can reach a background tab before its first layout.
		internal void ScrollToTop()
		{
			if ( ComputedStyle != null ) ScrollTo( Vector2.Zero );
		}

		internal void Refresh()
		{
			PendingText = null;
			details?.Delete( true );
			details = null;
			if ( Parent?.IsVisible == true ) PopulateSelection();
		}

		internal void PopulateSelection()
		{
			if ( page.SelectionCount > 1 )
			{
				details = AddChild( new SelectionForm( page ) );
				ShowSurface( false );
				return;
			}

			var model = page.Selection.FirstOrDefault();
			if ( model == null && page.Level != null ) model = page.Document.FindGroup( page.Level );
			details = AddChild<UI.Form>();
			Populate( details, page, model );
			ShowSurface( (model == null || model.IsOutput) && page.Document.HasSurfaceSettings );
		}

		// Only the heading and repair actions depend on the selection. Keep the
		// native enum controls bound to the document, even across shading edits.
		internal void PrepareSurface() => surface ??= AddChild( SurfaceForm( page, out blendRow ) );

		private void ShowSurface( bool show )
		{
			if ( show )
			{
				PrepareSurface();
				blendRow.Style.Display = page.Document.RequiresTranslucency ? DisplayMode.None : DisplayMode.Flex;
				SetChildIndex( details, 0 );
			}
			if ( surface != null ) surface.Style.Display = show ? DisplayMode.Flex : DisplayMode.None;
		}
	}

	private static bool CanRename( GraphPage page ) =>
		page is { SelectionCount: 1 } or { SelectionCount: 0, Level: not null };

	private void Rename()
	{
		if ( !CanRename( Current ) ) return;
		ShowDock( "properties" );
		var inspector = Current.Inspector;
		if ( inspector.Heading is not {} heading ) return;
		inspector.ScrollToTop();
		heading.BeginRename();
	}

	private static void Populate( UI.Form form, GraphPage page, GraphNode model )
	{
		var document = page.Document;
		// Post-process graphs have no surface settings. Show the final color and alpha instead.
		bool showOutput = model == null && document.Domain is NodeDomain.PostProcess or NodeDomain.Sky;
		if ( showOutput )
		{
			form.AddHeader( document.Domain == NodeDomain.Sky ? "Sky output" : "Post-process output", "output" );
			model = document.MaterialOutput;
		}

		var definition = model == null ? null : document.Describe( model );
		var heading = model == null || showOutput ? null : form.AddChild( new NodeHeading( page, model, definition ) );
		if ( model == null || model.Kind == "FunctionResult" )
		{
			if ( document.MaterialOutput is {} result )
			{
				Repairs( form, page, result );
				// Output values normally live on the canvas. Show damaged overrides here too.
				Span<float> values = stackalloc float[4];
				foreach ( var input in document.Describe( result )?.Parameters ?? [] )
				{
					if ( !input.IsEditable || result.Source( input.Name ) != null || !result.HasOverride( input ) ) continue;
					try { result.ReadValues( input, values[..input.Width] ); }
					catch ( GraphCompileException error ) { AddReset( form, page, result, input, error ); }
				}
			}
			if ( page.IsFunction ) FunctionOutputs( form, page );
			return;
		}

		if ( model.Kind == "CustomSlang" )
		{
			form.AddHeader( "Slang function", "code" );
			var code = form.AddChild<InspectorText>();
			code.Multiline = true;
			code.Property = EditorTypeLibrary.CreateProperty( "Slang", () => model.Slang,
				source => page.Run( () => page.Edit( "Edit Slang", () => model.SetSlang( document, source ), model.Id, "Slang" ) ) );
			code.OnTooltip = panel => GraphTooltip.Show( panel, "Slang", "In surface and sky graphs, place #include \"includes/file.slangh\" above your function. Return bool, int through int3 or float through float4. For multiple outputs use void with named out parameters of those types. Inputs also accept Texture2D, Texture3D, TextureCube and Texture2DArray. Click away to apply.", "string" );
			code.Style.FontFamily = "Cascadia Mono";
			code.Style.FontSize = 12;
			code.Style.Width = Length.Percent( 100 );
			code.Style.Height = 164;
			code.Style.MarginBottom = 8;
		}
		if ( model.Kind == "CommentNode" )
		{
			AddRow( form, EditorTypeLibrary.CreateProperty( "Color", () => model.Comment.Color,
				color => page.EditComment( model, model.Comment with { Color = color } ),
				[new DescriptionAttribute( "Tint the comment frame." )] ) );
			AddRow( form, EditorTypeLibrary.CreateProperty( "Shrink", () => model.Comment.Shrink,
				shrink => page.EditComment( model, model.Comment with { Shrink = shrink } ),
				[new DescriptionAttribute( "Fit the frame to its contents. Turn off to resize manually. Select nodes and press Alt+P to detach them." )] ) );
			AddDescription( form, () => model.Comment.Description,
				description => page.EditComment( model, model.Comment with { Description = description } ),
				"Shown below the title. Enter starts a new line. Click away to finish editing.", height: 96 );
			return;
		}

		if ( model.Kind == GraphDocument.GroupType )
		{
			GroupProperties( form, heading, page, model );
			return;
		}

		Repairs( form, page, model );
		if ( definition == null || (model.Kind == "SubgraphNode" && model.OverrideError != null) ) return;
		if ( model.Kind == "SubgraphInput" )
		{
			FunctionInput( form, page, model );
			if ( definition.EditableInput( "Default" ) is {} fallback ) Numeric( fallback );
			return;
		}
		if ( model.SupportsMaterialSettings )
		{
			var settings = EditorTypeLibrary.GetSerializedObject( new MaterialProperties( page, model, definition, form ) );
			foreach ( var property in settings )
				if ( property.HasAttribute<PropertyAttribute>() && property.ShouldShow() ) AddRow( form, property, compact: true );
		}
		if ( model.Kind == "Reroute" )
			Field( "Comment", () => model.RerouteComment, value => model.SetRerouteComment( document, value ) );
		if ( model.ParameterSource is {} id && document.Contains( id ) ) ShowSource( id, "Parameter" );
		if ( definition.ConstantWidth > 0 ) Numeric( null );
		if ( model.Kind == "ColorRamp" )
		{
			try
			{
				model.ReadRamp(); // Validate before the native control starts polling.
				Field( "Gradient", () => model.Gradient, value => document.SetRamp( model, value ) );
			}
			catch ( GraphCompileException error ) { AddReset( form, page, model, null, error ); }
		}
		foreach ( var choice in definition.Choices )
		{
			if ( !document.CanEditChoice( model, choice ) ) continue;
			if ( choice == ChannelNodes.Mask )
				AddField( form, choice.Label, new ComponentMaskControl( page, model ),
					panel => GraphTooltip.Show( panel, choice.Label, choice.Description, nameof( MaskChannels ), choice.Default ) );
			else if ( choice is SwitchChoice inputs )
			{
				var selector = new UI.DropDown { Tokenize = false };
				for ( int i = 0; i < inputs.Options.Length; i++ )
					selector.Options.Add( new( inputs.Labels[i].Name, null, inputs.Options[i] ) );
				selector.Value = inputs.Options.ElementAtOrDefault( model.SelectedIndex( inputs ) );
				selector.ValueChanged = value => page.SetChoice( model, inputs, inputs.Index( value ) );
				AddField( form, "Default", selector, panel => GraphTooltip.Show( panel, "Default",
					choice.Description, "Input", inputs.Labels.ElementAtOrDefault( inputs.DefaultIndex ).Name ) );

				form.AddHeader( "Inputs", "input" );
				var names = inputs.Labels.Select( label => label.Name ).ToArray();
				void SetNames( string[] next ) => Change( "InputNames", () => model.SetSwitchInputs( document, next ) );
				for ( int i = 0; i < names.Length; i++ )
				{
					int slot = i;
					AddRow( form, EditorTypeLibrary.CreateProperty( $"Input {i + 1}", () => names[slot],
						label => SetNames( [.. names[..slot], label.Trim(), .. names[(slot + 1)..]] ) ) );
				}
				var buttons = form.AddChild<UI.Toolbar>();
				var nextName = Enumerable.Range( 'A', SwitchChoice.MaxInputs ).Select( i => ((char)i).ToString() )
					.FirstOrDefault( name => !names.Contains( name, StringComparer.OrdinalIgnoreCase ) );
				buttons.AddButton( "Add Input", "add", () => SetNames( [.. names, nextName] ) ).Disabled = names.Length >= SwitchChoice.MaxInputs;
				buttons.AddButton( "Remove Last", "remove", () => SetNames( names[..^1] ) ).Disabled = names.Length <= 2;
			}
			else if ( choice.Property( model, index => page.SetChoice( model, choice, index ) ) is { } property )
				AddRow( form, property, compact: true );
		}
		if ( definition.InlineSetting is {} setting ) Numeric( setting );
		if ( definition.Toggle is {} toggle )
			Field( toggle.Name, () => model.Selected( toggle ) ?? false, value => document.SetToggle( model, toggle.Name, value ) );
		foreach ( var key in definition.Inputs )
		{
			if ( model.Source( key ) is {} source )
			{
				if ( model.IsOutput && document.Contains( source.Node ) ) ShowSource( source.Node, definition.PortLabel( key, false ) );
			}
			else if ( definition.EditableInput( key ) is {} input ) Numeric( input );
		}

		void ShowSource( string id, string label )
		{
			form.AddRow( label, new UI.Button( "Show source", "input", "flatbutton", () => page.FocusNode( id ) )
			{
				Tooltip = $"Select and frame the node connected to {label}."
			} );
		}

		void Field<T>( string key, Func<T> read, Action<T> set ) =>
			AddRow( form, EditorTypeLibrary.CreateProperty( key.ToTitleCase(), read, value => Change( key, () => set( value ) ) ) );

		void Change( string key, Action change )
		{
			if ( key == "Gradient" ) page.EditValue( form, model, key, change );
			else page.Run( () => page.Edit( "Change " + key, change, model.Id, key ) );
		}

		void Numeric( ShaderInput input )
		{
			var field = new GraphNumericField( document, model, input?.Width ?? definition.ConstantWidth, input );
			try
			{
				var property = page.ValueProperty( field, input?.Name, form );
				if ( field.IsSlider )
				{
					var sliders = new ParameterSliders( field, property );
					AddField( form, field.Label, sliders, panel => GraphTooltip.Property( panel, property, field ) );
					NumberDrag.Bind( sliders, field );
					ParameterSliders.AddRanges( form, page, field );
					return;
				}
				var control = AddRow( form, property, field: field );
				if ( !field.IsColor && (input == null || field.DragStep > 0) ) NumberDrag.Bind( control, field );
			}
			catch ( GraphCompileException error ) { AddReset( form, page, model, input, error ); }
		}
	}

	private static UI.Form SurfaceForm( GraphPage page, out Panel blendRow )
	{
		blendRow = null;
		var form = new UI.Form();
		form.AddHeader( "Surface settings", "layers" );
		// Give the icon and name of every blend mode the full dock width.
		form.StyleSheet.AddInline( """
			.form .field { flex-direction: column; align-items: stretch; gap: 4px; margin-bottom: 10px; }
			.form .field > .label { width: 100%; }
			""", "shadergraph-surface" );
		foreach ( var property in EditorTypeLibrary.GetSerializedObject( new SurfaceProperties( page ) ) )
		{
			if ( !property.HasAttribute<PropertyAttribute>() ) continue;
			foreach ( var button in AddRow( form, property ).Descendants.OfType<UI.Button>() )
				button.Tooltip = SurfaceProperties.Tips.Value.GetValueOrDefault( button.Value );
			if ( property.PropertyType == typeof( BlendMode ) ) blendRow = form.Children.Last();
		}
		return form;
	}
}

internal sealed partial class GraphPage
{
	internal void SetChoice( GraphNode model, ShaderChoice choice, int index )
	{
		if ( model.SelectedIndex( choice ) == index ) return;
		Run( () => Edit( "Change " + choice.Label, () => document.SetChoice( model, choice.Name, choice.Options[index] ), model.Id, choice.Name ) );
	}

	// Action-backed properties call their setter directly. Both the inline editor and inspector
	// write the typed field inside the same history gesture, including child vector components.
	internal SerializedProperty ValueProperty( GraphNumericField field, string port, Panel editor = null )
	{
		return field.CreateProperty( value =>
		{
			if ( field.IsUnchangedConstant( value ) ) return;
			document.History.BeginValue( "Change " + field.Label, level, field.Node.Id, port );
			try { field.Set( value ); }
			catch ( Exception error )
			{
				document.History.Cancel();
				owner.Report( error );
				return;
			}
			FinishValue( editor, field.Node, port );
		} );
	}

	internal void EditValue( Panel editor, GraphNode node, string port, Action change )
	{
		document.History.BeginValue( "Change " + port.ToTitleCase(), level, node.Id, port );
		try { change(); }
		catch ( Exception error )
		{
			document.History.Cancel();
			Report( error );
			return;
		}
		FinishValue( editor, node, port );
	}

	// Preview every sample. UpdateCallers commits once the drag or text edit ends.
	internal void FinishValue( Panel editor, GraphNode node = null, string port = null )
	{
		if ( !EditingValue( valueEditor ) ) valueEditor = ActiveEditor( editor );
		if ( valueEditor == null )
		{
			Commit();
			return;
		}

		if ( node != null ) Update( node, port );
		else if ( document.History.PendingEdit?.PreviewBindings is {} fields )
			foreach ( var (target, key) in fields.Keys ) Update( target, key );

		void Update( GraphNode model, string key )
		{
			RefreshBinding( model, key );
			RefreshInlineValue( model.Id, key );
		}
	}

	// Color pickers and gradient editors live on their own surface. Follow the popup's source
	// back to the form, including a color picker opened from a gradient stop.
	private static Panel ActiveEditor( Panel editor )
	{
		if ( editor == null || EditingValue( editor ) ) return editor;
		foreach ( var window in PanelWindow.All )
		{
			if ( !window.IsPopup || !window.Root.HasActive ) continue;
			var popup = window.Root.Children.OfType<UI.Popup>().FirstOrDefault();
			for ( var source = popup?.PopupSource; source != null; source = source is UI.Popup p ? p.PopupSource : source.Parent )
				if ( source == editor ) return popup;
		}
		return null;
	}

	// Keep typed samples in one undo step, just like a continuous drag.
	private static bool EditingValue( Panel editor ) => editor is { IsValid: true } &&
		(editor.HasActive || editor is InputValue && editor.HasFocus);

	internal void CancelNumber( Panel editor )
	{
		if ( valueEditor != editor || !document.History.EditingValue ) return;
		var edit = document.History.PendingEdit;
		valueEditor = null;
		document.History.Cancel();
		RefreshEdit( edit, false );
	}

	private Panel valueEditor;
}
