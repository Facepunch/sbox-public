using Editor.Graphs;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public sealed partial class View
{
	// XML documentation expands <br/> into a pair of tags. Rich labels expect HTML void elements.
	internal static UI.Label DocumentationLabel( string description ) =>
		new() { IsRich = true, Text = description.Replace( "<br></br>", "<br/>" ) };

	internal static Action<Panel> DocumentationTooltip( string description ) =>
		string.IsNullOrWhiteSpace( description ) ? null : panel => panel.AddChild( DocumentationLabel( description ) );

	protected override Stroke WireStroke( GraphSocket input, GraphSocket output, bool hovered )
	{
		bool Active( Node node ) => IsOverview ? _window.IsNodeActive( node ) : node.IsLive;

		if ( !hovered && output.Node is Card source && input.Node is Card target
			&& Active( source.Node ) && (target.Node is PoseResultNode || Active( target.Node )) )
			return Stroke.Solid( GraphColors.Green, HighlightWidth );

		return base.WireStroke( input, output, hovered );
	}

	private sealed class Port : GraphSocket
	{
		internal Port( Card owner, AnimPlug plug ) : base( owner, plug is AnimPlugOut, LinkType( plug.Type ) )
		{
			Plug = plug;
			InputSection = plug.Info.InputSection;
			if ( plug.Info.Property is {} property ) Tooltip = DisplayInfo.ForMember( property ).Description;
		}

		internal AnimPlug Plug { get; }
		internal UI.Label Label { get; set; }
		protected override void OnDetached() => Label = null;

		// Existing .ag documents store bend offsets by these keys.
		internal static string BendKey( WireBend bend ) => bend switch
		{
			WireBend.Middle => "x",
			WireBend.Across => "y",
			WireBend.Exit => "a",
			WireBend.Entry => "b",
			_ => throw new ArgumentOutOfRangeException( nameof( bend ) )
		};

		public override float? GetBendOffset( WireBend segment ) => (Plug as AnimPlugIn)?.GetHandleOffset( BendKey( segment ) );

		private static (string, Color) LinkType( Type type )
		{
			if ( type == typeof( PoseLink ) ) return ("Pose", Color.FromBytes( 79, 195, 247 ));
			if ( type == typeof( FloatLink ) ) return ("Float", GraphPortColors.Float);
			if ( type == typeof( BoolLink ) ) return ("Bool", GraphPortColors.Bool);
			if ( type == typeof( IDLink ) ) return ("ID", GraphColors.Yellow);
			if ( type == typeof( VectorLink ) ) return ("Vector", GraphPortColors.Vector3);
			if ( type == typeof( BoneMaskLink ) ) return ("Bone Mask", Color.FromBytes( 209, 154, 102 ));
			if ( type == typeof( LayerLink ) ) return ("Layer", Color.FromBytes( 255, 99, 71 ));
			if ( type == typeof( TargetLink ) ) return ("Target", Color.White);
			return ("Any", Color.White);
		}
	}

	private sealed class Card : NodeItem
	{
		private readonly View _view;
		private UI.Label _weight;
		internal Node Node { get; }
		internal Port[] Inputs { get; }
		internal Port[] Outputs { get; }

		public override string NodeId => Node.Identifier;
		public override HashSet<string> ExcludedNodes => (Node as CommentNode)?.ExcludedNodes;
		public override int CommentLayer => (Node as CommentNode)?.Layer ?? base.CommentLayer;
		public override string CommentText => (Node as CommentNode)?.Description;
		public override Rect? ShrinkBounds => Node is CommentNode { Shrink: true } comment ? new Rect( comment.Position, comment.Size ) : null;

		public override (GraphSocket Input, string Label)? Reroute
		{
			get
			{
				if ( Node is not RerouteNode reroute ) return null;
				// Existing graphs used the comment as the visible label.
				return (Inputs[0], string.IsNullOrWhiteSpace( reroute.Title ) ? reroute.Comment : reroute.Title);
			}
		}

		internal Card( View view, Node node ) : base( node.DisplayInfo.Name, node.DisplayInfo.Icon, node.PrimaryColor.Darken( 0.4f ) )
		{
			_view = view;
			Node = node;
			Inputs = node.Inputs.Select( input => new Port( this, input ) ).ToArray();
			Outputs = node.Outputs.Select( output => new Port( this, output ) ).ToArray();
			Activated += () => view._window.NavigateInto( node );
			if ( node is CommentNode comment )
			{
				IsBackdrop = true;
				Color = comment.Color == CommentColor.Neutral
					? Color.FromBytes( 52, 52, 52 )
					: CommentTint( comment.Color ).Desaturate( 0.5f ).Darken( 0.56f );
				Size = Vector2.Max( comment.Size, new Vector2( 64 ) );
			}
			else if ( node is RerouteNode ) Size = new Vector2( 48, 24 );
			else Size = new Vector2( 168, GraphCanvas.GridSpacing * (1 + Math.Max( Inputs.Length, Outputs.Length )) + node.ExpandSize.y );
		}

		protected override void Build( NodePanel panel )
		{
			if ( IsBackdrop )
			{
				panel.SetComment();
				return;
			}

			panel.OnTooltip = DocumentationTooltip( Node.DisplayInfo.Description );
			if ( Node is RerouteNode )
			{
				panel.AddClass( "anim-reroute" );
				panel.Header.Style.BackgroundColor = Color.Transparent;
				panel.Header.SetChildIndex( panel.Header.AddChild( new SocketPanel( Inputs[0] ) ), 0 );
				panel.Header.AddChild( new SocketPanel( Outputs[0] ) );
				RefreshDebug();
				return;
			}
			if ( Node is VariationDataNode variation )
			{
				var badge = panel.Header.Add.Icon( "call_split" );
				var overridden = variation.HasVariationOverride( Node.Root.SelectedVariationID );
				badge.Style.FontColor = overridden ? Color.Green : Color.White.WithAlpha( 0.5f );
				badge.Tooltip = overridden ? "Overridden in this variation" : "Inherited from the parent variation";
			}
			if ( Node is SelectorNode or ParameterizedSelectorNode or IDBasedSelectorNode )
				panel.Header.Add.Icon( "login" ).Tooltip = "Chooses an option on entry and holds it until the next entry.";

			panel.UseSocketColumns();
			foreach ( var port in Inputs )
			{
				var socket = new SocketPanel( port );
				if ( Node is IReorderableInputNode reorderable && reorderable.CanReorderInput( (AnimPlugIn)port.Plug ) )
					panel.AddSocket( socket, new ReorderGrip( this, port, reorderable ) );
				else
					panel.AddSocket( socket, port.Plug.DisplayInfo.Name );
			}
			foreach ( var port in Outputs )
				port.Label = panel.AddSocket( new SocketPanel( port ), port.Plug.DisplayInfo.Name );

			if ( Node is StateMachineLayerNode ) _weight = panel.AddRow().Add.Label( "" );
			RefreshDebug();
		}

		private static Color CommentTint( CommentColor color ) => color switch
		{
			CommentColor.White => Color.White,
			CommentColor.Red => Color.Red,
			CommentColor.Blue => Color.Blue,
			CommentColor.Yellow => Color.Yellow,
			CommentColor.Purple => Color.Magenta,
			CommentColor.Orange => Color.Orange,
			_ => Color.Green
		};

		internal void RefreshDebug()
		{
			if ( Panel == null || IsBackdrop ) return;
			var highlight = Node.HighlightOutlineColor;
			Panel.Outline = highlight.a > 0 ? highlight : (Color?)null;
			if ( Node is StateMachineLayerNode layer && _weight != null )
				_weight.Text = layer.HasLiveLayerWeight ? layer.LiveLayerWeight.ToString( "0.00" ) : "–";
			foreach ( var port in Outputs )
			{
				if ( port.Label != null && Node.LiveOutputLabel( port.Plug.Identifier ) is {} label )
					port.Label.Text = label;
			}
		}

		/// <summary>Preview the order in the panel tree. Only the drop edits the graph.</summary>
		private sealed class ReorderGrip : CanvasPanel.Handle
		{
			private readonly Card _card;
			private readonly IReorderableInputNode _reorderable;
			private readonly SocketPanel _socket;
			private int _index, _first, _last;

			internal ReorderGrip( Card card, Port source, IReorderableInputNode reorderable )
			{
				_card = card;
				_reorderable = reorderable;
				_socket = source.Panel;
				Positioned = false;
				MovementAxis = Axis.Vertical;
				Style.Position = _socket.Style.Position = PositionMode.Relative;
				Style.AlignItems = Align.Center;
				Style.FlexGrow = 1;
				Style.Height = 22;
				Style.MarginLeft = -4;
				Style.PaddingLeft = 4;
				Style.Set( "border-radius", "3px" );
				Style.Cursor = "ns-resize";
				Tooltip = "Drag to reorder inputs. Esc to cancel.";

				var label = Add.Label( source.Plug.DisplayInfo.Name );
				label.Style.PointerEvents = PointerEvents.None;
				label.Style.MarginRight = 4;
				var icon = Add.Icon( "drag_indicator" );
				icon.Style.MarginLeft = Length.Auto;
				icon.Style.PointerEvents = PointerEvents.None;
			}

			private AnimPlugIn Input( int index ) => (AnimPlugIn)_card.Inputs[index].Plug;

			protected override bool OnDragStart( MousePanelEvent e )
			{
				// Fixed sockets such as Base stay outside the sortable range.
				_first = _last = _index = Parent.SiblingIndex;
				while ( _first > 0 && _reorderable.CanReorderInput( Input( _first - 1 ) ) ) --_first;
				while ( _last + 1 < _card.Inputs.Length && _reorderable.CanReorderInput( Input( _last + 1 ) ) ) ++_last;
				Parent.Style.ZIndex = 1;
				Style.BackgroundColor = GraphColors.Blue;
				return true;
			}

			protected override void OnDragMove( Vector2 delta )
			{
				const float step = GraphCanvas.GridSpacing;
				var position = Math.Clamp( _index + delta.y / step, _first, _last );
				var slot = (int)MathF.Round( position );
				Parent.Parent.SetChildIndex( Parent, slot );

				// Keep the label, socket and attached wire under the pointer between slots.
				Style.Top = _socket.Style.Top = (position - slot) * step;
			}

			protected override void OnDragFinish( bool cancelled )
			{
				if ( !_socket.IsValid || Parent?.Parent is not {} column ) return;
				Parent.Style.ZIndex = null;
				Style.BackgroundColor = null;
				Style.Top = _socket.Style.Top = null;
				if ( cancelled || _card._view._rebuild )
				{
					column.SetChildIndex( Parent, _index );
					return;
				}

				var target = Parent.SiblingIndex;
				if ( target == _index ) return;
				_reorderable.ReorderInput( Input( _index ), Input( target ) );
				_card._view.Commit( "Reorder Inputs" );
			}
		}
	}
}
