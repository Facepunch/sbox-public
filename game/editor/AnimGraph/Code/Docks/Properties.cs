using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// Properties panel that shows editable properties for the selected node,
/// or the graph settings when nothing is selected.
/// </summary>
public class Properties : Panel
{
	private const string DocumentationExpandedCookie = "AnimGraph.DocumentationExpanded";
	private const string DebugExpandedCookie = "AnimGraph.DebugExpanded";

	private readonly Window _window;
	private readonly UI.Toolbar _header;
	private readonly UI.IconPanel _icon;
	private readonly UI.Label _heading;
	private readonly UI.Button _rename, _open;
	private readonly Panel _sheet;
	private PropertiesPreview _miniPreview;
	private Panel _debugBody;
	private object _target;
	private string _detail;

	internal Node LiveDebugNode => _debugBody?.IsVisible == true ? _target as Node : null;

	private string _currentAnim;
	private Nodes.AnimationPoseNode _poseNode;

	public Action<SerializedProperty> PropertyUpdated { get; set; }
	public Action TargetChanged { get; set; }

	public object Target
	{
		get => _target;
		set
		{
			if ( value == _target )
				return;

			_target = value;
			Rebuild();
			TargetChanged?.Invoke();
		}
	}

	public Properties( Window window )
	{
		_window = window;
		Style.FlexDirection = FlexDirection.Column;
		Style.MinHeight = 0;
		_header = AddChild<UI.Toolbar>();
		_icon = _header.Add.Icon( "settings" );
		_heading = _header.Add.Label( "Graph Settings" );
		_heading.AddEventListener( "ondoubleclick", () => StartRename() );
		_header.AddSpacer();
		_rename = _header.AddButton( "", "edit", () => StartRename() );
		_rename.Tooltip = "Rename node (F2)";
		_open = _header.AddButton( "", "open_in_full", () => _window.GetNavigationAction( Target )?.Action() );
		_sheet = Add.Panel();
		_sheet.Style.FlexDirection = FlexDirection.Column;
		_sheet.Style.FlexGrow = 1;
		_sheet.Style.MinHeight = 0;
		_sheet.Style.Padding = 6;
		_sheet.Style.RowGap = 4;
		_sheet.Style.Overflow = OverflowMode.Scroll;
	}

	private void Rebuild()
	{
		UpdateHeader();
		if ( _target is AnimationClipInfo or AnimationClipNode or AnimationPoseNode )
		{
			if ( _miniPreview == null )
			{
				_miniPreview = AddChild( new PropertiesPreview( _window.Graph ) );
				_miniPreview.Style.Height = 250;
				_miniPreview.Style.FlexGrow = 0;
				_miniPreview.Style.FlexShrink = 0;
				SetChildIndex( _miniPreview, 1 );
			}
			_miniPreview.Style.Display = DisplayMode.Flex;
		}
		else if ( _miniPreview != null )
		{
			_miniPreview.Style.Display = DisplayMode.None;
		}

		SyncPreview();
		RebuildSheet();
	}

	/// <summary>
	/// Rebuild the sheet in place, for when the values behind it changed - a variation swap, say.
	/// </summary>
	internal void Refresh() => Rebuild();

	internal void NavigationContextChanged()
	{
		if ( _target is null )
			return;

		UpdateHeader();
		RebuildSheet();
	}

	/// <summary>
	/// Play a specific animation in the mini preview.
	/// </summary>
	public void PlayAnimation( string name )
	{
		_currentAnim = name;
		_poseNode = null;

		_miniPreview?.SetAnimation( name );
	}

	/// <summary>
	/// Show an animation held at a pose node's fixed time.
	/// </summary>
	public void ShowPose( Nodes.AnimationPoseNode pose )
	{
		PlayAnimation( pose.AnimationName );
		_poseNode = pose;
		if ( _miniPreview != null ) _miniPreview.Pose = pose;
	}

	/// <summary>
	/// Keep the mini preview on whatever the inspector is showing - the clip of the variation being
	/// edited, which changes when the target, its data or the selected variation changes.
	/// </summary>
	private void SyncPreview()
	{
		if ( _miniPreview == null ) return;
		_miniPreview.Graph = _window.Graph;
		_miniPreview.PlaybackRate = _target is Nodes.AnimationClipNode animationClip ? animationClip.SpeedMultiplier : 1f;

		switch ( _target )
		{
			case AnimationClipInfo clip when clip.AnimationName != _currentAnim || _poseNode is not null:
				PlayAnimation( clip.AnimationName );
				break;
			case Nodes.AnimationClipNode clip when clip.AnimationName != _currentAnim || _poseNode is not null:
				PlayAnimation( clip.AnimationName );
				break;
			case Nodes.AnimationPoseNode pose when pose.AnimationName != _currentAnim || _poseNode != pose:
				ShowPose( pose );
				break;
		}
	}

	/// <summary>
	/// Update header and sheet without rebuilding the layout (avoids flicker).
	/// </summary>
	public void UpdateClipInfo()
	{
		UpdateHeader();
	}

	private void RebuildSheet()
	{
		_sheet.DeleteChildren( true );
		_debugBody = null;
		if ( _target == null ) return;

		var so = _target.GetSerialized();
		var editing = false;
		void Commit( SerializedProperty property ) => _window.CommitChange(
			property == null ? "Edit Properties" : $"Edit {property.Name}", _window.GetPropertyChangeScope( property ) );

		so.OnPropertyStartEdit += _ => editing = true;
		so.OnPropertyChanged += property =>
		{
			PropertyUpdated?.Invoke( property );
			UpdateHeader();
			SyncPreview();
			if ( !editing ) Commit( property );
		};
		so.OnPropertyFinishEdit += property =>
		{
			editing = false;
			Commit( property );
		};

		var variation = _target as VariationDataNode;
		if ( variation != null )
		{
			var id = _window.SelectedVariationID;
			var inherited = id != Variation.DefaultVariationID && !variation.HasVariationOverride( id );
			if ( id != Variation.DefaultVariationID )
			{
				var source = _window.GetVariationDataSource( variation, id );
				var banner = _sheet.AddChild<UI.Toolbar>();
				banner.Add.Label( inherited ? $"Inherits from {source}" : $"Overrides for {id}" );
				banner.AddSpacer();
				banner.AddButton( inherited ? "Override" : "Revert", inherited ? "edit_note" : "undo",
					() => _window.SetVariationOverride( variation, id, inherited ) );
			}

			if ( so.TryGetProperty( VariationDataNode.SelectedDataProperty, out var data ) )
			{
				var sheet = AddProperties( [data] );
				if ( inherited )
				{
					sheet.Style.Opacity = 0.6f;
					sheet.Style.PointerEvents = PointerEvents.None;
				}
			}
		}

		if ( _target is StateMachineNode.Conduit conduit ) AddConduitRow( conduit );

		var properties = so.Where( p => FilterProperty( p, _target is AnimationClipInfo )
			&& (variation == null || p.Name != VariationDataNode.SelectedDataProperty) ).Select( ListEditor.Prepare ).ToList();
		if ( properties.Count > 0 ) AddProperties( properties );

		if ( _target is StateMachineNode.State state && _window.SelectedStateMachine is { } machine )
		{
			AddButtonRow( "Edit Layer Data", "layers", () => _window.NavigateInto( state.LayerGraph ) );
			AddTransitionPriority( machine, state );
			AddConvertButton( state );
		}

		if ( _target is Node { HasDebugContent: true } node )
		{
			_debugBody = Section( "Debug", "bug_report", DebugExpandedCookie );
			node.BuildDebugPanel( _debugBody );
		}
		AddDocumentation( _target );
	}

	private UI.ControlSheet AddProperties( List<SerializedProperty> properties )
	{
		var sheet = _sheet.AddChild( new UI.ControlSheet { Target = properties } );
		sheet.Rebuild();
		return sheet;
	}

	private void AddDocumentation( object target )
	{
		var type = target switch
		{
			Node node => node.GetType(),
			Nodes.StateMachineNode.State => typeof( Nodes.StateMachineNode.State ),
			Nodes.StateMachineNode.Conduit => typeof( Nodes.StateMachineNode.Conduit ),
			StateMachineCanvas.SharedSelection shared => shared.DocumentationType,
			_ => null
		};

		if ( type is null )
			return;

		var description = DisplayInfo.ForType( type ).Description;
		if ( string.IsNullOrWhiteSpace( description ) )
			return;

		var body = Section( "Documentation", "help", DocumentationExpandedCookie );
		var label = body.AddChild( View.DocumentationLabel( description ) );
		label.Style.WhiteSpace = WhiteSpace.Normal;
		label.Style.Opacity = 0.8f;
	}

	private Panel Section( string title, string icon, string cookie = null )
	{
		var bar = _sheet.AddChild<UI.Toolbar>();
		var body = _sheet.Add.Panel();
		body.Style.FlexDirection = FlexDirection.Column;
		body.Style.FlexShrink = 0;
		body.Style.RowGap = 2;
		if ( cookie == null )
		{
			bar.Add.Icon( icon );
			bar.Add.Label( title );
			return body;
		}

		var expanded = ProjectCookie.Get( cookie, false );
		body.Style.Display = expanded ? DisplayMode.Flex : DisplayMode.None;
		bar.AddToggle( title, icon, expanded, value =>
		{
			body.Style.Display = value ? DisplayMode.Flex : DisplayMode.None;
			ProjectCookie.Set( cookie, value );
		} );
		return body;
	}

	private void AddConduitRow( StateMachineNode.Conduit conduit )
	{
		var list = Section( "Transition Rules", "route" );
		var index = 0;
		foreach ( var transition in conduit.Transitions )
			AddRoute( list, new StateMachineNode.TransitionRoute( transition, conduit.To, false ), index++ );
		if ( index == 0 )
			list.Add.Label( $"No rules for {conduit.From} → {conduit.To}" ).Style.FontColor = GraphColors.Red;
	}

	private void AddTransitionPriority( StateMachineNode machine, StateMachineNode.State state )
	{
		var routes = machine.GetOrderedTransitions( state );
		var list = Section( "Transition Priority", "low_priority" );
		if ( routes.Count == 0 ) list.Add.Label( "No outgoing transitions" ).Style.Opacity = 0.6f;
		for ( var i = 0; i < routes.Count; ++i )
		{
			var route = routes[i];
			AddRoute( list, route, i, index =>
			{
				if ( MoveTransition( machine, state, route.Transition, index ) ) RebuildSheet();
			} );
		}
	}

	private void AddRoute( Panel list, StateMachineNode.TransitionRoute route, int index, Action<int> reorder = null )
	{
		var row = list.Add.Panel();
		row.Style.AlignItems = Align.Center;
		if ( reorder != null ) row.AddChild( new ReorderHandle( reorder ) );
		var name = route.Transition.TransitionName;
		var text = $"{index + 1}. {(string.IsNullOrWhiteSpace( name ) ? "Transition" : name)} → {route.TargetState}";
		var action = row.AddChild( new UI.Button( text, route.IsGlobal ? "public" : "route", () => _window.SelectTransition( route.Transition ) ) );
		action.Style.FlexGrow = 1;
		action.Style.MinWidth = 0;
		action.Help = ConditionSummary( route.Transition );
		action.Tooltip = $"{text}\n{action.Help}";
	}

	private bool MoveTransition( Nodes.StateMachineNode machine, Nodes.StateMachineNode.State state, Nodes.TransitionNode transition, int newIndex )
	{
		if ( !machine.MoveTransition( state, transition, newIndex ) )
			return false;

		_window.PushGraphUndo( "Reorder Transitions" );
		machine.Update();
		_window.PushGraphRedo();
		return true;
	}

	private static string ConditionSummary( Nodes.TransitionNode transition )
		=> DescribeCondition( transition.GetConnectedNode( transition.Condition ), 0 );

	private static string DescribeCondition( Node node, int depth )
	{
		if ( node is null )
			return "No condition";

		if ( depth >= 3 )
			return node.DisplayInfo.Name ?? node.GetType().Name;

		return node switch
		{
			Nodes.BoolParameterNode parameter => string.IsNullOrWhiteSpace( parameter.ParameterName ) ? "Bool Parameter" : parameter.ParameterName,
			Nodes.ConstBoolNode constant => constant.Value ? "Always" : "Never",
			Nodes.NotNode not => $"not {DescribeInput( not, not.Value, depth )}",
			Nodes.AndNode and => and.Conditions.Count == 0
				? "Always"
				: string.Join( " and ", and.Conditions.Select( x => DescribeInput( and, x.Input, depth ) ) ),
			Nodes.OrNode or => $"{DescribeInput( or, or.A, depth )} or {DescribeInput( or, or.B, depth )}",
			Nodes.StateCompletedConditionNode completed => completed.AtClipEnd ? "At clip end" : "State completed",
			Nodes.TimeConditionNode time => TimeConditionSummary( time ),
			Nodes.FloatComparisonNode comparison => FloatComparisonSummary( comparison ),
			_ => node.DisplayInfo.Name ?? node.GetType().Name,
		};
	}

	private static string DescribeInput( Node owner, NodeInput input, int depth )
	{
		var source = owner.GetConnectedNode( input );
		var summary = DescribeCondition( source, depth + 1 );
		return source is Nodes.AndNode or Nodes.OrNode ? $"({summary})" : summary;
	}

	private static string FloatComparisonSummary( Nodes.FloatComparisonNode comparison )
	{
		var value = comparison.GetConnectedNode( comparison.Value )?.DisplayInfo.Name ?? "Value";
		var comparand = comparison.GetConnectedNode( comparison.Comparand )?.DisplayInfo.Name ?? comparison.ComparisonValue.ToString( "0.##" );
		var symbol = comparison.Comparison switch
		{
			GraphBuilder.FloatComparison.GreaterThanEqual => "≥",
			GraphBuilder.FloatComparison.LessThanEqual => "≤",
			GraphBuilder.FloatComparison.NearEqual => "≈",
			GraphBuilder.FloatComparison.GreaterThan => ">",
			GraphBuilder.FloatComparison.LessThan => "<",
			_ => "?",
		};

		return $"{value} {symbol} {comparand}";
	}

	private static string TimeConditionSummary( Nodes.TimeConditionNode time )
	{
		var value = time.GetConnectedNode( time.ValueInput )?.DisplayInfo.Name ?? time.Value.ToString( "0.##" );
		return $"{TimeConditionName( time.Type )} {ComparisonSymbol( time.Operator )} {value}";
	}

	private static string TimeConditionName( GraphBuilder.StateMachineBuilder.TimeComparisonType type ) => type switch
	{
		GraphBuilder.StateMachineBuilder.TimeComparisonType.PercentageThroughState => "State progress",
		GraphBuilder.StateMachineBuilder.TimeComparisonType.PercentageThroughSyncEvent => "Sync event progress",
		_ => "Elapsed time",
	};

	private static string ComparisonSymbol( GraphBuilder.StateMachineBuilder.TimeComparison comparison ) => comparison switch
	{
		GraphBuilder.StateMachineBuilder.TimeComparison.LessThan => "<",
		GraphBuilder.StateMachineBuilder.TimeComparison.LessThanEqual => "≤",
		GraphBuilder.StateMachineBuilder.TimeComparison.GreaterThan => ">",
		_ => "≥",
	};

	private void AddConvertButton( Nodes.StateMachineNode.State state )
	{
		if ( _window.StateMachineCanvas is not { } canvas )
			return;

		switch ( state.Type )
		{
			case Nodes.StateMachineNode.StateType.BlendTree when StateMachineCanvas.CanConvertToStateMachineState( state ):
				AddButtonRow( "Convert to State Machine State", "hub", () =>
				{
					canvas.ConvertStateType( state, Nodes.StateMachineNode.StateType.StateMachine );
					RebuildSheet();
				} );
				break;
			case Nodes.StateMachineNode.StateType.StateMachine:
				AddButtonRow( "Convert to Blend Tree State", "account_tree", () =>
				{
					canvas.ConvertStateType( state, Nodes.StateMachineNode.StateType.BlendTree );
					RebuildSheet();
				} );
				break;
		}
	}

	private void AddButtonRow( string text, string icon, Action clicked ) => _sheet.AddChild( new UI.Button( text, icon, clicked ) );

	private static bool FilterProperty( SerializedProperty property, bool hideAnimName )
	{
		if ( property.HasAttribute<HideAttribute>() ) return false;
		if ( !property.HasAttribute<PropertyAttribute>() ) return false;
		if ( hideAnimName && property.Name == "AnimationName" ) return false;
		return true;
	}

	private void UpdateHeader()
	{
		var (title, detail, icon, tint) = _target switch
		{
			AnimationClipInfo clip => ("Animation Clip", clip.AnimationName, "movie", GraphColors.Green),
			Node node => (DisplayInfo.ForType( node.GetType() ).Name ?? node.GetType().Name,
				string.IsNullOrWhiteSpace( node.Title ) ? node.DisplayInfo.Name : node.Title, node.DisplayInfo.Icon ?? "account_tree", node.PrimaryColor),
			Parameter p => ($"{AnimParameterUI.TypeName( p.Type )} Parameter", p.Name, AnimParameterUI.Icon( p.Type ), AnimParameterUI.Color( p.Type )),
			VirtualParameter p => ($"Virtual {AnimParameterUI.TypeName( p.Type )} Parameter", p.Name, AnimParameterUI.Icon( p.Type ), AnimParameterUI.Color( p.Type )),
			StateMachineNode.State state => ("State", state.Name, "animation", GraphColors.Red),
			StateMachineNode.Conduit c => ("Conduit", $"{c.From} → {c.To}", "route", GraphColors.Pink),
			StateMachineCanvas.SharedSelection shared => (shared.Title, null, shared.Icon, Color.White),
			Blend2DNode.BlendPoint point => ("Blend Point", point.Name, "grain", GraphColors.Blue),
			Blend1DNode.BlendPoint point => ("Blend Point", point.Name, "linear_scale", GraphColors.Blue),
			_ => ("Graph Settings", null, "settings", Color.White)
		};
		_detail = string.IsNullOrWhiteSpace( detail ) || detail == title ? null : detail;
		_heading.Text = _detail == null ? title : $"{title}  ·  {_detail}";
		_icon.Text = icon;
		_icon.Style.FontColor = tint;
		_rename.Style.Display = _target is Node ? DisplayMode.Flex : DisplayMode.None;
		var navigation = _window.GetNavigationAction( _target );
		_open.Style.Display = navigation == null ? DisplayMode.None : DisplayMode.Flex;
		_open.Tooltip = navigation?.Text;
	}

	private void RenameNode( Node node, string title )
	{
		if ( node.Title == title )
			return;

		node.Title = title;
		UpdateHeader();
		PropertyUpdated?.Invoke( node.GetSerialized().GetProperty( nameof( Node.Title ) ) );
		_window.CommitChange( "Rename Node", GraphChangeScope.EditorOnly );
	}

	internal bool StartRename()
	{
		if ( _target is not Node node ) return false;
		Prompt.Name( _header, "Node title", "Rename", _detail, title => RenameNode( node, title ) );
		return true;
	}
}
