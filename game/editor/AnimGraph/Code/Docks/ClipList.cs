using Editor.Graphs;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// Dock panel listing the animation clips compiled against the graph's target skeleton.
/// Items can be dragged onto the graph to create animation clip or pose nodes.
/// </summary>
public class ClipList : Panel, AssetSystem.IEventListener
{
	private Data _graph;
	private readonly UI.TreeView<string> _listView;
	private readonly UI.TextEntry _filter;
	private readonly UI.Label _empty;
	private readonly UI.Button _import;
	private readonly UI.Button _type;
	private readonly UI.Button _used;
	private ClipFilter _typeFilter;
	private bool _usedOnly;
	private readonly bool _editing;
	private readonly Dictionary<string, ClipMetadata> _metadata = new( StringComparer.OrdinalIgnoreCase );
	private string _lastSkeleton;
	private HashSet<string> _pendingSelection;
	private bool _sortAscending = true;
	private HashSet<string> _referenced = new( StringComparer.OrdinalIgnoreCase );

	public Action<string> OnClipSelected { get; set; }

	public ClipList( Data graph, bool editing = true )
	{
		_graph = graph;
		_editing = editing;
		_typeFilter = editing ? ClipFilter.All : ClipFilter.Animations;
		Style.FlexDirection = FlexDirection.Column;
		_filter = AddChild( new UI.TextEntry { Icon = "search", Placeholder = "Search clips...", OnTextEdited = _ => Rebuild() } );
		var bar = AddChild<UI.Toolbar>();
		var menu = new UI.Menu();
		foreach ( var option in Enum.GetValues<ClipFilter>() )
			menu.AddOption( option.ToString(), () => { _typeFilter = option; Rebuild(); } );
		_type = bar.AddMenu( _typeFilter.ToString(), "filter_list", menu );
		bar.AddSpacer();
		bar.AddToggle( "", "swap_vert", false, reverse => { _sortAscending = !reverse; Rebuild(); } ).Tooltip = "Reverse order";
		_used = bar.AddToggle( "", "link", false, value => { _usedOnly = value; Rebuild(); } );
		_used.Tooltip = "Only show clips used in this graph";
		if ( !editing ) _used.Style.Display = DisplayMode.None;
		_import = bar.AddButton( "", "file_download", ImportAnimation );
		_listView = AddChild( new UI.TreeView<string>
		{
			OnRow = BindRow,
			OnSelect = path => OnClipSelected?.Invoke( path ),
			CanDrag = _ => editing,
			Comparer = StringComparer.OrdinalIgnoreCase
		} );
		_listView.Style.FlexGrow = 1;
		_empty = Add.Label( "" );
		_empty.Style.Margin = 12;
		EditorEvent.Register( this );
	}

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		base.OnDeleted();
	}

	private void BindRow( TreeRow row, string path )
	{
		var clip = GetMetadata( path );
		var warning = GetClipWarning( clip );
		row.Text = System.IO.Path.GetFileNameWithoutExtension( path );
		row.IconName = clip.Icon;
		row.Icon.Style.FontColor = warning.Length > 0 ? Color.Yellow : IsReferenced( path ) ? Color.Cyan : Color.White;
		row.Tooltip = $"{path}\n{clip.Type} {clip.Timing} ({clip.FrameCount} frames)\n{warning}".TrimEnd();
		if ( row.UserData is not UI.Label details )
		{
			details = row.Content.Add.Label( "" );
			details.Style.Opacity = 0.65f;
			details.Style.MarginRight = 8;
			row.UserData = details;
		}
		details.Text = clip.Timing;
	}

	internal Node[] CreateNodes( int row, Vector2 position )
	{
		var path = _listView.GetRowItem( row );
		// The tree retains selections hidden by the search filter.
		IEnumerable<string> paths = _listView.Selection.Count > 1 && _listView.IsSelected( path )
			? _listView.Roots.Where( _listView.IsSelected )
			: [path];
		return paths.Select( (clip, index) =>
		{
			Node node = GetMetadata( clip ).FrameCount == 1
				? new Nodes.AnimationPoseNode { AnimationName = clip }
				: new Nodes.AnimationClipNode { AnimationName = clip };
			node.Position = position + new Vector2( 0, index * 5 * GraphCanvas.GridSpacing );
			return node;
		} ).ToArray();
	}

	internal void SetGraph( Data graph )
	{
		_pendingSelection = null;
		_listView.ClearSelection();
		_graph = graph;
		Rebuild();
	}

	internal void ClearSelection()
	{
		_pendingSelection = null;
		_listView.ClearSelection();
		OnClipSelected?.Invoke( "" );
	}

	public void Rebuild()
	{
		if ( !string.Equals( _lastSkeleton, _graph?.TargetSkeleton, StringComparison.OrdinalIgnoreCase ) )
		{
			_pendingSelection = null;
			_listView.ClearSelection();
			_metadata.Clear();
		}
		_lastSkeleton = _graph?.TargetSkeleton;
		_import.Disabled = string.IsNullOrWhiteSpace( _lastSkeleton )
			|| Skeleton.Load( _lastSkeleton ) is not { IsValid: true, IsError: false, BoneCount: > 0 };
		_import.Tooltip = !_import.Disabled ? "Import animations for this skeleton" : "Choose a valid target skeleton before importing animations";

		_referenced = GetReferencedAnimations();

		var filter = _filter?.Text?.Trim() ?? "";
		var keywords = new KeywordFilter( filter );
		var typeFilter = _typeFilter;
		_type.Text = typeFilter.ToString();
		var filtered = (_graph?.SelectedVariation.CompatibleClips ?? [])
			.Where( n => keywords.Matches( System.IO.Path.GetFileName( n ), n ) )
			.Where( n => !_usedOnly || _referenced.Contains( n ) )
			.Where( n => typeFilter == ClipFilter.All || MatchesType( GetMetadata( n ), typeFilter ) );

		var sorted = (_sortAscending
			? filtered.OrderBy( System.IO.Path.GetFileNameWithoutExtension ).ThenBy( n => n )
			: filtered.OrderByDescending( System.IO.Path.GetFileNameWithoutExtension ).ThenByDescending( n => n )).ToArray();

		_listView.Roots = sorted;
		_listView.Style.Display = sorted.Length > 0 ? DisplayMode.Flex : DisplayMode.None;
		_empty.Style.Display = sorted.Length == 0 ? DisplayMode.Flex : DisplayMode.None;
		_empty.Text = string.IsNullOrWhiteSpace( _lastSkeleton )
			? "Choose a target skeleton to see its animation clips."
			: !string.IsNullOrEmpty( filter ) || typeFilter != ClipFilter.All ? "No clips match these filters."
			: _usedOnly ? "No clips are used by this graph."
			: "No animation clips use this skeleton. Use Import Animation to add one.";

		if ( _pendingSelection is { } pending )
		{
			var available = sorted.Where( pending.Contains ).ToArray();
			if ( available.Length == 0 )
				return;

			_pendingSelection = null;
			foreach ( var selection in available )
				_listView.Select( selection, add: true );
			_listView.ScrollTo( available[0] );
			OnClipSelected?.Invoke( available[0] );
		}
	}

	private void ImportAnimation()
	{
		var dialog = new ImportAnimationDialog( Project.Current.GetAssetsPath(), _graph.TargetSkeleton );
		dialog.Imported = assets =>
		{
			if ( !this.IsValid() )
				return;

			_filter.Text = "";
			_typeFilter = ClipFilter.All;
			_usedOnly = false;
			_used.SetClass( "active", false );
			_listView.ClearSelection();
			_pendingSelection = assets.Select( asset => asset.Path ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			Rebuild();
		};
		dialog.Show();
	}

	void AssetSystem.IEventListener.OnAssetSystemChanges() => Rebuild();

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset.AssetType.FileExtension == "anim" )
			_metadata.Remove( asset.Path );

		if ( asset.AssetType.FileExtension is "anim" or "skel" )
			Rebuild();
	}

	private enum ClipFilter
	{
		All,
		Animations,
		Poses,
		Additive
	}

	private static bool MatchesType( ClipMetadata clip, ClipFilter filter ) => filter switch
	{
		ClipFilter.Animations => clip.FrameCount > 1 && !clip.IsAdditive,
		ClipFilter.Poses => clip.FrameCount == 1,
		ClipFilter.Additive => clip.IsAdditive,
		_ => true
	};

	internal ClipMetadata GetMetadata( string path )
	{
		if ( _metadata.TryGetValue( path, out var metadata ) )
			return metadata;

		var clip = Clip.Load( path );
		metadata = clip is { IsValid: true, IsError: false }
			? new ClipMetadata( clip.FrameCount, clip.Duration, clip.IsAdditive )
			: new ClipMetadata( 0, 0f, false );
		_metadata[path] = metadata;
		return metadata;
	}

	internal string GetClipWarning( ClipMetadata clip ) => clip.FrameCount == 0
		? "This clip could not be loaded. Check its compilation errors."
		: !_editing && clip.IsAdditive ? "Needs a base pose" : "";

	internal readonly record struct ClipMetadata( int FrameCount, float Duration, bool IsAdditive )
	{
		public string Type { get; } = FrameCount switch
		{
			0 => "Unavailable",
			1 => IsAdditive ? "Additive pose" : "Pose",
			_ => IsAdditive ? "Additive" : "Animation"
		};
		public string Timing { get; } = FrameCount switch
		{
			> 1 => $"{Duration:0.##}s",
			1 => "1 frame",
			_ => ""
		};
		public string Icon => FrameCount == 0 ? "error_outline" : IsAdditive ? "layers" : FrameCount == 1 ? "image" : "movie";
	}

	private HashSet<string> GetReferencedAnimations()
	{
		var set = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var node in _graph?.AllNodes ?? [] )
		{
			var name = node switch
			{
				Nodes.AnimationClipNode clip => clip.AnimationName,
				Nodes.AnimationPoseNode pose => pose.AnimationName,
				_ => null
			};

			if ( !string.IsNullOrEmpty( name ) )
				set.Add( name );
		}

		return set;
	}

	public bool IsReferenced( string animName ) => _referenced.Contains( animName );

	internal void OnGraphEdited()
	{
		if ( _graph?.TargetSkeleton != _lastSkeleton )
		{
			Rebuild();
			return;
		}

		// keep referenced markers fresh
		var referenced = GetReferencedAnimations();
		if ( !referenced.SetEquals( _referenced ) )
			Rebuild();
	}
}

/// <summary>
/// Readonly info about an animation clip, displayed in the properties panel
/// when a clip is selected in the animation list.
/// </summary>
public class AnimationClipInfo
{
	private readonly Clip _clip;

	[Property, Sandbox.ReadOnly, Title( "Name" )]
	public string AnimationName { get; }

	[Property, Sandbox.ReadOnly]
	public float Duration => _clip?.Duration ?? 0f;

	[Property, Sandbox.ReadOnly, Title( "Frames" )]
	public int FrameCount => _clip?.FrameCount ?? 0;

	[Property, Sandbox.ReadOnly, Title( "FPS" )]
	public float FrameRate => _clip?.FrameRate ?? 0f;

	[Property, Sandbox.ReadOnly, Title( "Additive" )]
	public bool IsAdditive => _clip?.IsAdditive ?? false;

	[Property, Sandbox.ReadOnly, Title( "Skeleton" )]
	public string SkeletonName => _clip?.SkeletonName ?? "";

	public AnimationClipInfo( string name )
	{
		AnimationName = name;
		_clip = string.IsNullOrWhiteSpace( name ) ? null : Clip.Load( name );
	}
}
