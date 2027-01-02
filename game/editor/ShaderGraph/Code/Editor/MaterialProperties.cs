using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Expose only the two editable surface properties to the inspector.</summary>
internal sealed class SurfaceProperties( GraphPage page )
{
	// The native enum buttons expose their values but not their descriptions.
	// Share the same help across all tabs, including after a document is reopened.
	[SkipHotload]
	internal static readonly Lazy<Dictionary<object, string>> Tips = new( () =>
		EditorTypeLibrary.GetType<SurfaceProperties>().Properties
			.Select( p => p.PropertyType ).Where( t => t.IsEnum ).Distinct()
			.SelectMany( EditorTypeLibrary.GetEnumDescription )
			.ToDictionary( e => e.ObjectValue, e => e.Description ) );

	[Property, WideMode, Description( "Choose whether scene lighting affects this surface." )]
	public ShadingModel ShadingModel
	{
		get => page.Document.ShadingModel;
		set => Change( nameof( ShadingModel ), () => page.Document.SetSurface( shading: value ) );
	}

	[Property, WideMode, Description( "Choose how the surface uses Opacity to show or hide what is behind it." )]
	public BlendMode BlendMode
	{
		get => page.Document.BlendMode;
		set => Change( nameof( BlendMode ), () => page.Document.SetSurface( blend: value ) );
	}

	[Property, WideMode, Title( "Render Face" ), Description( "Choose which sides to draw, or leave the choice to each material." )]
	public RenderFace RenderFace
	{
		get => page.Document.RenderFace;
		set => Change( nameof( RenderFace ), () => page.Document.SetSurface( faces: value ) );
	}

	private void Change( string port, Action apply ) =>
		page.Run( () => page.Edit( "Change " + port.ToTitleCase(), apply, port: port ) );
}

/// <summary>The native inspector reads these properties directly from the graph, including on undo.</summary>
internal sealed class MaterialProperties( GraphPage page, GraphNode node, NodeDefinition type, Panel editor )
{
	private GraphDocument Document => page.Document;
	public bool HasImage => type.HasImage;
	public bool CanBind => HasImage || !page.IsFunction;
	public bool HasBinding => node.Kind is not ("Texture3D" or "Texture2DArray") && CanBind && !string.IsNullOrWhiteSpace( Name ) && Document.Domain != NodeDomain.PostProcess;
	public bool CanUseAttribute => HasBinding && node.Kind != "MultiSwitch";
	public bool HasGroup => HasBinding && !IsAttribute;
	public bool HasPriority => HasGroup && node.Kind != "MultiSwitch";
	public bool HasSuffix => HasImage && !IsAttribute && Document.Domain != NodeDomain.PostProcess;
	public bool CanSlide => type.ConstantWidth is 1 or 2 || node.IsIntegerConstant;
	public bool CanChooseColor => type.ConstantWidth >= 3 && !node.IsIntegerConstant;
	public bool HasStep => type.ConstantWidth > 0 && !node.IsIntegerConstant && node.ControlType != NumericControl.Color;

	[Property, ShowIf( nameof( HasImage ), true ), ImageAssetPath]
	[Description( "Choose or drop a texture. Right-click to enter or copy a path, or clear the image." )]
	public string Image
	{
		get => node.ImagePath ?? "";
		set => AssignImage( value );
	}

	[Property, ShowIf( nameof( HasImage ), true ), Title( "Default color" )]
	[Description( "Used when no image is assigned. An assigned image takes priority." )]
	public Color DefaultColor
	{
		get => node.TextureDefault ?? node.TextureResetColor;
		set => page.EditValue( editor, node, nameof( DefaultColor ), () => Document.SetTextureDefault( node, value ) );
	}

	[Property, ShowIf( nameof( CanBind ), true )]
	[Description( "Name the parameter to expose it outside this graph. Leave blank to keep it local." )]
	public string Name
	{
		get => HasImage ? node.TextureName ?? "" : node.ParameterName;
		set => Change( nameof( Name ), () => Document.SetMaterialParameter( node, value, IsAttribute && !string.IsNullOrWhiteSpace( value ) ) );
	}

	[Property, ShowIf( nameof( CanUseAttribute ), true ), Title( "Render attribute" )]
	[Description( "Set this parameter from rendering code. Turn off to expose it in the Material Editor." )]
	public bool IsAttribute
	{
		get => HasImage ? node.TextureAttribute : node.UsesRenderAttribute;
		set => Change( nameof( IsAttribute ), () => Document.SetParameterAttribute( node, value ) );
	}

	[Property, ShowIf( nameof( HasGroup ), true ), Title( "Group" )]
	[Description( "Section in the Material Editor. Leave blank to use the default section." )]
	public string MaterialGroup
	{
		get => node.ParameterGroup;
		set => Change( nameof( MaterialGroup ), () => Document.SetMaterialGroup( node, group: value ) );
	}

	[Property, ShowIf( nameof( HasPriority ), true )]
	[Description( "Sort order within the material group. Lower numbers appear first." )]
	public int Priority
	{
		get => node.ParameterOrder;
		set => page.EditValue( editor, node, nameof( MaterialGroup ), () => Document.SetMaterialGroup( node, priority: value ) );
	}

	[Property, ShowIf( nameof( HasSuffix ), true ), Title( "File suffix" )]
	[Description( "Filename suffix for matching textures in the Material Editor, such as normal or color." )]
	public string FileSuffix
	{
		get => node.TextureSuffix;
		set => Change( nameof( FileSuffix ), () => Document.SetTextureSuffix( node, value ) );
	}

	[Property, ShowIf( nameof( CanSlide ), true )]
	[Description( "Show a slider for each component. You can still type values outside the range." )]
	public bool Slider
	{
		get => Control == NumericControl.Slider;
		set => Control = value ? NumericControl.Slider : NumericControl.Auto;
	}

	[Property, ShowIf( nameof( CanChooseColor ), true )]
	[Description( "Choose how to edit this value in the graph. Color also enables the Material Editor color picker." )]
	public NumericControl Control
	{
		get => node.ControlType;
		set => Change( nameof( Control ), () => Document.SetParameterControl( node, value ) );
	}

	[Property, ShowIf( nameof( HasStep ), true ), MinMax( 0, float.MaxValue )]
	[Description( "Increment for node arrows, dragging and exposed material controls. Zero hides the arrows and uses the default precision. Type a value for exact control." )]
	public float Step
	{
		get => node.ParameterStep;
		set => page.EditValue( editor, node, nameof( Step ), () => Document.SetParameterStep( node, value ) );
	}

	private void Change( string key, Action apply ) =>
		page.Run( () => page.Edit( "Change " + key.ToTitleCase(), apply, node.Id, key ) );

	private int request;

	// Validate asynchronously before opening an undo step. A later drop or clear wins.
	private async void AssignImage( string path )
	{
		var current = ++request;
		var original = node.ImagePath;
		bool IsCurrent() => page.IsOpen && current == request && Document.FindNodeOrDefault( node.Id ) == node && node.ImagePath == original;
		try
		{
			var image = await GraphAssets.LoadImagePick( path );
			if ( IsCurrent() ) Change( nameof( Image ), () => Document.SetImage( node, image ) );
		}
		catch ( Exception error )
		{
			if ( IsCurrent() ) page.Report( error );
		}
	}
}

/// <summary>Validate a whole parameter name on Enter or focus loss. Intermediate text can be an invalid identifier.</summary>
internal sealed class InspectorText : Sandbox.UI.TextEntry
{
	private bool edited;
	internal void SelectAll() => Label.SetSelection( 0, TextLength );

	// A detached inspector stops ticking, so its queued blur can arrive after a save or tab switch.
	private ShaderGraphWindow.InspectorPanel inspector;

	public override void OnValueChanged()
	{
		if ( edited ) return;
		edited = true;
		inspector = Ancestors.OfType<ShaderGraphWindow.InspectorPanel>().FirstOrDefault();
		if ( inspector != null ) inspector.PendingText = this;
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" ) Commit( cancel: true );
		base.OnButtonTyped( e );
	}

	protected override void OnBlur( PanelEvent e )
	{
		base.OnBlur( e );
		Commit();
	}

	internal void Commit( bool cancel = false )
	{
		if ( !edited ) return;
		edited = false;
		if ( inspector?.PendingText == this ) inspector.PendingText = null;
		inspector = null;
		if ( !cancel ) base.OnValueChanged();
	}
}
