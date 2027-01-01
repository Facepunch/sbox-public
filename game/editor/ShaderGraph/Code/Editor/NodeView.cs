using Editor.Graphs;
using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed class ShaderSocket( NodeView owner, GraphNode node, string port, int width, bool output, NodeDefinition definition ) :
	GraphSocket( owner, output, PortType( definition, port, width, output ) )
{
	private static readonly Color GenericColor = Color.FromBytes( 86, 182, 194 );

	internal static (string, Color) PortType( NodeDefinition type, string port, int width, bool output )
	{
		var kind = type?.PortKind( port, output ) ?? NumberKind.Float;
		if ( kind == NumberKind.Bool ) return ("bool", GraphPortColors.Bool);
		if ( kind == NumberKind.Int ) return (kind.SlangType( width ), GraphPortColors.Int);

		var input = output ? null : type?.Parameter( port );
		if ( input?.IsInteger == true )
			return ($"{NumberKind.Int.SlangType( width )} ({kind.SlangType( width )} when wired)", GraphPortColors.Int);

		var texture = output ? type?.TextureOutput( port ) : input?.TextureKind;
		if ( texture != null ) return TextureType( texture );
		return width switch
		{
			1 => ("float", GraphPortColors.Float),
			2 => ("float2", GraphPortColors.Vector2),
			3 => ("float3", GraphPortColors.Vector3),
			4 => ("float4", GraphPortColors.Vector4),
			_ => ("Scalar or vector", GenericColor)
		};
	}

	internal static (string, Color) TextureType( string kind ) => (kind == "TextureSampler" ? "Texture2D" : kind, GenericColor);

	internal readonly GraphNode Model = node;
	internal string NodeId => Model.Id;
	public override float? GetBendOffset( WireBend segment ) => Model.HandleOffset( Port, segment );
	internal readonly string Port = port;
	internal int Width = width;

	internal void RefreshWidth( NodeDefinition definition )
	{
		Width = definition.PortWidth( Port, IsOutput );
		SetType( PortType( definition, Port, Width, IsOutput ) );
	}

	internal string Label { get; init; }
	internal string Highlight { get; set; }
	internal InputValue Value { get; set; }

	protected override void OnDetached() => Value = null;
}

internal sealed class NodeView : NodeItem
{
	internal GraphNode Model { get; }
	private readonly string headerOutput;
	private readonly NodeDefinition definition;
	private readonly GraphPage page;
	private readonly bool columns;
	internal readonly List<ShaderSocket> Sockets = new();

	public override string NodeId => Model.Id;
	public override HashSet<string> ExcludedNodes => IsBackdrop ? Model.Comment.ExcludedNodes : null;
	public override int CommentLayer => IsBackdrop ? Model.Comment.Layer : base.CommentLayer;
	public override string CommentText => IsBackdrop ? Model.Comment.Description : null;
	public override Rect? ShrinkBounds => IsBackdrop && Model.Comment.Shrink ? new Rect( Model.Position, Model.Comment.Size ) : null;

	public override (GraphSocket Input, string Label)? Reroute =>
		Model.Kind == "Reroute" && Sockets.FirstOrDefault( socket => !socket.IsOutput ) is {} input ? (input, Model.Title) : null;

	internal NodeView( GraphNode model, NodeDefinition type, GraphPage page )
		: this( model, type, page, Describe( model, type, page.Document ) ) { }

	private NodeView( GraphNode model, NodeDefinition type, GraphPage page, DisplayInfo info )
		: base( info.Name, info.Icon, Accent( model, type ) )
	{
		Model = model;
		this.page = page;
		Tooltip = info.Description;
		IsBackdrop = model.Kind == "CommentNode";
		if ( IsBackdrop )
		{
			Size = model.Comment.Size;
			return;
		}
		if ( type == null || model.Kind == GraphDocument.GroupType ) return;
		var layout = GraphLayout.SocketLayout( model, type );
		headerOutput = layout.HeaderOutput;
		definition = type;
		columns = layout.Columns;
		if ( model.Kind == "Reroute" ) Size = GraphLayout.RerouteSize;
		else EstimateRows( layout.Rows );
	}

	// Use a compact width in the overview. Placement reserves the full width until measured.
	internal void EstimateRows( int rows ) => Size = GraphLayout.NodeSize( rows ).WithX( Size.x );

	protected override void OnBoundsChanged()
	{
		if ( Model.GroupId != null ) page.InvalidateInterface();
	}

	protected override void Build( NodePanel panel )
	{
		panel.Tooltip = null;
		panel.OnTooltip = ShowTooltip;
		if ( Model.Bypass.Length > 0 ) panel.Style.Opacity = 0.55f;
		if ( definition != null )
		{
			foreach ( var choice in definition.Choices )
			{
				if ( !choice.ShowOnNode ) continue;
				if ( choice == ChannelNodes.Mask ) panel.AddRow().AddChild( new ComponentMaskControl( page, Model ) );
				else panel.AddRow().AddChild( new NodeChoice( page, Model, choice ) );
			}
		}
		if ( definition?.InlineSetting is {} setting )
		{
			var row = panel.AddRow();
			row.Add.Label( setting.Label );
			row.AddChild( new InputValue( page, new( page.Document, Model, setting.Width, setting ) ) );
		}
		if ( columns ) panel.UseSocketColumns();
		if ( Model.Kind == "Reroute" )
		{
			panel.AddClass( "reroute" );
			panel.Header.Style.BackgroundColor = Color.Transparent;
			RefreshReroute();
		}
		if ( IsBackdrop )
		{
			RefreshComment();
			return;
		}
		if ( page.ShowsPreview( Model ) ) page.AddThumbnail( panel, Model, page.Document.Describe( Model ) );
		var group = Model.Kind == GraphDocument.GroupType;
		var inputs = group ? Sockets.Count( s => !s.IsOutput ) : 0;
		var moveInputs = inputs > 1 || Model.IsMultiSwitch || (Model.Kind == "FunctionResult" && Model.Returns.CanReorder);
		var moveOutputs = group && Sockets.Count - inputs > 1;
		foreach ( var socket in Sockets )
			BuildSocket( panel, socket, socket.IsOutput ? moveOutputs : moveInputs );
		RefreshConstant();
	}

	internal void RefreshSetting( string port )
	{
		if ( Panel == null ) return;
		if ( definition?.InlineSetting?.Name == port )
			Panel.Descendants.OfType<InputValue>().FirstOrDefault()?.Refresh();
		if ( definition?.FindChoice( port )?.ShowOnNode != true ) return;
		foreach ( var field in Panel.Descendants.OfType<NodeChoice>() ) field.Refresh();
	}

	// Use the existing channel rows for vector components. All rows edit one property.
	internal void RefreshConstant()
	{
		if ( definition is not { ConstantWidth: > 0 } constant || Panel == null ) return;
		bool inHeader = constant.ConstantWidth == 1 || Model.ControlType == NumericControl.Color;
		GraphNumericField field = null;
		foreach ( var socket in Sockets )
		{
			bool header = socket.Port == headerOutput;
			if ( header != inHeader )
			{
				socket.Value?.Delete( true );
				socket.Value = null;
				continue;
			}

			if ( socket.Value is { NeedsRebuild: false } )
			{
				socket.Value.Refresh();
				continue;
			}

			socket.Value?.Delete( true );
			field ??= new GraphNumericField( page.Document, Model, constant.ConstantWidth, null );
			var row = socket.Panel.Parent;
			int component = (constant.PreviewChannel( socket.Port ) ?? 0) - 1;
			socket.Value = row.AddChild( new InputValue( page, field, component, socket.Label ) );
			row.SetChildIndex( socket.Value, header ? row.GetChildIndex( socket.Panel ) : 0 );
		}
	}

	// The property sheet can keep its controls when the inspector heading is unchanged.
	internal bool RefreshTitle( GraphDocument document )
	{
		var oldTitle = Title;
		var oldColor = Color;
		var type = document.Describe( Model );
		var info = Describe( Model, type, document );
		Title = info.Name;
		Tooltip = info.Description;
		if ( Panel != null )
		{
			if ( Model.Kind == "Reroute" ) RefreshReroute();
			else Panel.Title.Text = Title;
		}
		if ( IsBackdrop ) RefreshComment();
		return oldTitle != Title || oldColor != Color;
	}

	internal void RefreshComment()
	{
		var comment = Model.Comment;
		Color = Accent( Model, null );
		if ( !comment.Shrink ) Size = comment.Size;
		Panel?.SetComment();
	}

	// A reroute has exactly one input and output. Keep both on the wire, with space to grab the middle.
	private void RefreshReroute()
	{
		var note = Panel.ChildrenOfType<Sandbox.UI.Label>().FirstOrDefault();
		if ( string.IsNullOrWhiteSpace( Model.RerouteComment ) )
		{
			note?.Delete( true );
			return;
		}
		note ??= Panel.Add.Label( "", "note" );
		Panel.SetChildIndex( note, 0 );
		note.Tooltip = note.Text = Model.RerouteComment;
	}

	// A long custom name may be elided on the canvas. Keep the full name and operation available on hover.
	private void ShowTooltip( Panel panel )
	{
		var operation = OperationName( Model, definition );
		var name = Title == operation ? Title : $"{Title} ({operation})";
		var help = Model.Bypass.Length > 0 ? $"Muted. Passing through {Model.Bypass}. Press M to enable." : Tooltip;
		GraphTooltip.Show( panel, name, help );
	}

	internal static string OperationName( GraphNode node, NodeDefinition type ) => node.Kind switch
	{
		GraphDocument.GroupType => "Group",
		"SubgraphNode" => "Function",
		"CommentNode" => "Comment",
		_ => type?.DisplayName ?? node.Kind
	};

	internal static Color Accent( GraphNode node, NodeDefinition type ) => node.Kind switch
	{
		"CommentNode" => node.Comment.Color switch
		{
			CommentColor.Neutral => Color.FromBytes( 52, 52, 52 ),
			CommentColor.White => Color.FromBytes( 92, 99, 109 ),
			CommentColor.Red => Color.FromBytes( 143, 63, 66 ),
			CommentColor.Blue => Color.FromBytes( 49, 92, 144 ),
			CommentColor.Yellow => Color.FromBytes( 135, 103, 32 ),
			CommentColor.Purple => Color.FromBytes( 106, 75, 149 ),
			CommentColor.Orange => Color.FromBytes( 150, 77, 37 ),
			_ => Color.FromBytes( 47, 107, 77 )
		},
		"Result" or "FunctionResult" or "LayerBlend" => Color.FromBytes( 80, 106, 59 ),
		GraphDocument.GroupType or "SubgraphNode" => Color.FromBytes( 53, 103, 91 ),
		_ => type?.Category switch
		{
			"Texture" or "Texture/Noise" => Color.FromBytes( 126, 72, 58 ),
			"Input" or "Camera" => Color.FromBytes( 54, 88, 131 ),
			"Vector" or "Transform" or "Channel" => Color.FromBytes( 93, 75, 130 ),
			"Color" => Color.FromBytes( 129, 100, 46 ),
			_ => Color.FromBytes( 72, 78, 90 )
		}
	};

	private void ShowSocketTooltip( Panel panel, ShaderSocket socket )
	{
		string value = null;
		if ( !socket.IsOutput && page.Document.Describe( socket.Model ) is {} type && type.EditableInput( socket.Port ) is {} input )
			value = GraphTooltip.Default( socket.Model, input, type.IsBoolean( socket.Port, false ), useOverride: true );

		GraphTooltip.Show( panel, socket.Label, socket.Tooltip, socket.TypeName, value, socket.Tint.Hex );
	}

	private void BuildSocket( NodePanel panel, ShaderSocket socket, bool movable )
	{
		var handle = new SocketPanel( socket ) { Tooltip = null, OnTooltip = tip => ShowSocketTooltip( tip, socket ) };
		if ( socket.Highlight != null ) handle.AddClass( socket.Highlight );
		var header = panel.Header;
		if ( Model.Kind == "Reroute" )
		{
			header.AddChild( handle );
			if ( !socket.IsOutput ) header.SetChildIndex( handle, 0 );
			return;
		}

		if ( socket.IsOutput && socket.Port == headerOutput )
		{
			header.AddClass( "primary" );
			header.AddChild( handle );
		}
		else
		{
			var caption = panel.AddSocket( handle, socket.Label, movable ? page.MovePort : null );
			caption.OnTooltip = handle.OnTooltip;
			if ( !socket.IsOutput ) page.UpdateValue( socket );
		}
	}

	internal static DisplayInfo Describe( GraphNode model, NodeDefinition definition, GraphDocument document )
	{
		var title = model.InstanceName( definition );
		if ( model.ParameterSource is {} id && document.FindNodeOrDefault( id ) is {} owner )
			return new() { Name = title ?? owner.BindingName( NodeCatalog.Find( owner.Kind ) ) ?? "Missing parameter", Icon = "link", Description = definition?.Description };
		switch ( model.Kind )
		{
			case "CommentNode":
				return new() { Name = model.Comment.Title, Description = string.IsNullOrWhiteSpace( model.Comment.Description ) ? definition?.Description : model.Comment.Description, Icon = "notes" };
			case "FunctionResult":
				return new() { Name = title ?? "Function Output", Description = "Connect the values this function returns to other graphs.", Icon = "output" };
			case "Result" when document.Domain == NodeDomain.Sky:
				return new() { Name = title ?? "Sky Output", Description = "Set the sky color for each viewing direction.", Icon = "wb_twilight" };
			case "Result":
				return document.Domain == NodeDomain.PostProcess
					? new() { Name = title ?? "Post-process Output", Description = "Set the final color and alpha of the screen effect.", Icon = "output" }
					: new() { Name = title ?? "Surface Output", Description = "Connect material channels here. Set shading and blending in Properties.", Icon = "output" };
			case GraphDocument.GroupType:
				return new() { Name = title ?? "Group", Description = model.GroupDescription ?? "Double-click to edit the nodes inside this group.", Icon = "folder" };
			case "SubgraphNode":
				return new() { Name = title ?? "Function", Description = definition?.Description ?? "Double-click to open the shared function. Saving changes affects every graph that uses it.", Icon = "functions" };
		}

		return new() { Name = title ?? definition?.DisplayName ?? model.Kind, Description = definition?.Description, Icon = definition?.Icon ?? "account_tree" };
	}
}
