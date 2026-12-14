using Sandbox.ModelDoc.Document;
using Sandbox.UI.Construct;
using System.Globalization;
using MeshData = Sandbox.Model.ModelMeshInfo.MeshData;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using PhysicsBody = Sandbox.PhysicsGroupDescription.BodyPart;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

// Read from the compiled model only; never writes the document
internal sealed class ModelDocCompiledPreview : Panel
{
	private static readonly List<Entry> s_none = [];

	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocPreview _preview;
	private readonly Panel _summary;
	private readonly TextEntry _filter;
	private readonly TreeView<Entry> _tree;
	private readonly HashSet<string> _known = new( StringComparer.Ordinal );
	private readonly Dictionary<Entry, List<Entry>> _filtered = [];
	private readonly Dictionary<TreeRow, Entry> _rows = [];
	private HashSet<string> _savedOpen;
	private List<Entry> _roots = [];
	private List<Entry> _shownRoots = [];
	private MeshData[] _meshes = [];
	private Model _listedModel;
	private string _listedPath;
	private bool _filtering;
	private bool _restoring;
	private Entry _selected;
	private Entry _hovered;

	public ModelDocCompiledPreview( ModelDocPresenter presenter, ModelDocPreview preview )
	{
		_presenter = presenter;
		_preview = preview;
		_preview.CompiledHighlight = DrawHighlight;
		AddClass( "modeldoc-compiled" );

		_summary = Add.Panel( "compiled-summary" );

		var main = Add.Panel( "compiled-main" );
		var bar = main.Add.Panel( "modeldoc-tool-bar" );
		_filter = bar.AddChild( new TextEntry { Placeholder = "Filter Compiled Data", Icon = "search" } );
		_filter.AddClass( "grow" );
		_filter.OnTextEdited = _ => Populate();
		bar.AddChild( new PanelButton( null, "unfold_more", "iconbutton compact", () => ExpandAll( true ) ) { Tooltip = "Expand All" } );
		bar.AddChild( new PanelButton( null, "unfold_less", "iconbutton compact", () => ExpandAll( false ) ) { Tooltip = "Collapse All" } );

		// Keyed by path, so open and selected rows survive a recompile rebuilding every entry
		_tree = main.AddChild( new TreeView<Entry>
		{
			Comparer = new KeyComparer(),
			GetChildren = VisibleChildren,
			GetParent = x => x.Parent,
			GetTooltip = RowTooltip,
			OnRow = BindRow,
			OnSelectionChanged = SelectionChanged,
			OnActivate = JumpToSource,
			ExpandOnDoubleClick = false
		} );
		_tree.AddClass( "grow" );

		EditorEvent.Register( this );
		Rebuild();
	}

	public override void OnDeleted()
	{
		base.OnDeleted();
		EditorEvent.Unregister( this );
		if ( _preview.CompiledHighlight == DrawHighlight )
			_preview.CompiledHighlight = null;
	}

	public void Refresh()
	{
		if ( _listedModel == _preview.PreviewModel )
			return;

		Rebuild();
	}

	// Recompiles reload the same Model in place, so the reference check above never sees them
	[Event( "model.reload" )]
	private void OnModelReload( Model model )
	{
		if ( model == _listedModel )
			Rebuild();
	}

	public override void Tick()
	{
		base.Tick();

		_hovered = null;
		if ( !_tree.HasHovered )
			return;

		foreach ( var (row, entry) in _rows )
		{
			if ( row.RowIndex >= 0 && row.HasHovered )
			{
				_hovered = entry;
				return;
			}
		}
	}

	private void Rebuild()
	{
		var model = _preview.PreviewModel;
		var valid = model is not null && !model.IsError;
		if ( model?.ResourcePath != _listedPath )
		{
			_known.Clear();
			_savedOpen = null;
			_selected = null;
			CloseAll();
		}

		_listedModel = model;
		_listedPath = model?.ResourcePath;
		_meshes = valid ? model.MeshInfo?.Meshes ?? [] : [];
		_roots = valid ? BuildEntries( model ) : [];

		// Rows seen for the first time take their default, everything else keeps what the user left it at
		foreach ( var entry in AllEntries() )
		{
			if ( !_known.Add( entry.Key ) || !entry.DefaultOpen )
				continue;

			if ( _filtering )
				_savedOpen?.Add( entry.Key );
			else
				_tree.Open( entry );
		}

		BuildSummary( valid ? model : null );
		Populate();
	}

	private void Populate()
	{
		var filter = (_filter.Text ?? "").Trim();
		var filtering = filter.Length > 0;

		if ( filtering && !_filtering )
			_savedOpen = _tree.OpenItems.Select( x => x.Key ).ToHashSet( StringComparer.Ordinal );

		// A filter opens exactly the path to each match; clearing it puts back what was open before
		if ( filtering || _filtering )
			CloseAll();

		_filtered.Clear();
		if ( filtering )
		{
			foreach ( var root in _roots )
				MarkVisible( root, false, filter );
		}
		else if ( _filtering && _savedOpen is not null )
		{
			foreach ( var entry in AllEntries().Where( x => _savedOpen.Contains( x.Key ) ) )
				_tree.Open( entry );
			_savedOpen = null;
		}

		_filtering = filtering;
		_shownRoots = filtering ? [.. _roots.Where( _filtered.ContainsKey )] : _roots;
		_rows.Clear();
		_hovered = null;
		_tree.Roots = _shownRoots;
		_tree.Refresh();

		var key = _selected?.Key;
		_selected = key is null ? null : AllEntries().FirstOrDefault( x => x.Key == key && IsShown( x ) );
		_restoring = true;
		if ( _selected is null )
			_tree.ClearSelection();
		else
			_tree.Select( _selected );
		_restoring = false;
	}

	private IEnumerable<Entry> VisibleChildren( Entry entry ) =>
		!_filtering ? entry.Children : _filtered.TryGetValue( entry, out var children ) ? children : s_none;

	private bool IsShown( Entry entry ) => !_filtering || _filtered.ContainsKey( entry );

	// Matches show with their whole subtree, and everything above a match opens so it can be seen
	private bool MarkVisible( Entry entry, bool parentMatched, string filter )
	{
		var matches = entry.Title.Contains( filter, StringComparison.OrdinalIgnoreCase ) ||
			entry.Detail.Contains( filter, StringComparison.OrdinalIgnoreCase );

		var below = false;
		var children = new List<Entry>();
		foreach ( var child in entry.Children )
		{
			below |= MarkVisible( child, parentMatched || matches, filter );
			if ( _filtered.ContainsKey( child ) )
				children.Add( child );
		}

		if ( parentMatched || matches || below )
			_filtered[entry] = children;
		if ( below )
			_tree.Open( entry );

		return matches || below;
	}

	private IEnumerable<Entry> AllEntries() => _roots.SelectMany( SelfAndDescendants );

	private static IEnumerable<Entry> SelfAndDescendants( Entry entry ) =>
		entry.Children.SelectMany( SelfAndDescendants ).Prepend( entry );

	private void CloseAll()
	{
		foreach ( var entry in _tree.OpenItems.ToArray() )
			_tree.Close( entry );
	}

	private void ExpandAll( bool open )
	{
		foreach ( var root in _shownRoots )
		{
			if ( open )
				_tree.Open( root, recursive: true );
			else
				_tree.Close( root, recursive: true );
		}
	}

	private void SelectionChanged()
	{
		if ( _restoring )
			return;

		var cursor = _tree.CursorItem;
		_selected = cursor is not null && _tree.IsSelected( cursor ) ? cursor : _tree.Selection.LastOrDefault();
		Apply( _selected );
	}

	private void BindRow( TreeRow row, Entry entry )
	{
		_rows[row] = entry;
		row.Text = entry.Title;
		row.SetClass( "dim", entry.Dim );

		var icon = entry.Kind == EntryKind.BodyGroupChoice && IsActiveChoice( entry )
			? "preview_outliner_body_group_choice_active"
			: entry.Icon;
		row.Icon.Style.SetBackgroundImage( $"/tools/images/modeldoc_editor/{icon}.png" );

		var detail = row.Content.ChildrenCount > 0 ? (PanelLabel)row.Content.GetChild( 0 ) : row.Content.Add.Label( "", "detail" );
		detail.Text = entry.Detail;
	}

	private static string RowTooltip( Entry entry )
	{
		var text = entry.Detail.Length > 0 ? $"{entry.Title} · {entry.Detail}" : entry.Title;
		if ( !string.IsNullOrWhiteSpace( entry.Tooltip ) )
			text += $"\n{entry.Tooltip}";
		return $"{text}\nDouble-click to select the source node";
	}

	private void Apply( Entry entry )
	{
		if ( entry is null || _preview.PreviewSceneModel is not { } sceneModel )
			return;

		switch ( entry.Kind )
		{
			case EntryKind.BodyGroupChoice when entry.Parent?.Data is Model.BodyPart part && entry.Data is Model.BodyPart.Choice choice:
				sceneModel.MeshGroupMask = (sceneModel.MeshGroupMask & ~part.Mask) | choice.Mask;
				_tree.RebindRows();
				break;

			case EntryKind.MaterialGroup when entry.Data is string group:
				sceneModel.SetMaterialGroup( group );
				break;

			case EntryKind.Material when entry.Parent?.Data is string group:
				sceneModel.SetMaterialGroup( group );
				break;
		}
	}

	private bool IsActiveChoice( Entry entry ) =>
		entry.Parent?.Data is Model.BodyPart part && entry.Data is Model.BodyPart.Choice choice &&
		_preview.PreviewSceneModel is { } sceneModel && (sceneModel.MeshGroupMask & part.Mask) == choice.Mask;

	private void JumpToSource( Entry entry )
	{
		if ( _presenter.Document is not { } document )
			return;

		var nodes = document.RootNode.SelfAndDescendants().Where( x => !x.IsLegacyAnimation ).ToList();
		if ( FindSource( nodes, entry ) is { } source && _presenter.Select( source.Path ) )
			return;

		_presenter.ReportStatus( $"No node in this document matches compiled '{entry.Title}'." );
	}

	private static ModelDocNode FindSource( List<ModelDocNode> nodes, Entry entry )
	{
		ModelDocNode Find( Func<ModelDocNode, bool> match ) => nodes.FirstOrDefault( match );

		switch ( entry.Kind )
		{
			case EntryKind.Category:
				return Find( x => x.ClassName == (string)entry.Data );

			case EntryKind.BodyGroup:
				return Find( x => x.ClassName == "BodyGroup" && Same( x.Name, entry.Title ) );

			case EntryKind.BodyGroupChoice:
				{
					var group = FindSource( nodes, entry.Parent );
					var choices = group?.Children.Where( x => x.ClassName == "BodyGroupChoice" ).ToList() ?? [];
					return choices.FirstOrDefault( x => Same( x.Name, entry.Title ) ) ??
						(entry.Index < choices.Count ? choices[entry.Index] : group);
				}

			case EntryKind.MaterialGroup:
				return Find( x => x.ClassName is "MaterialGroup" or "DefaultMaterialGroup" && Same( x.Name, (string)entry.Data ) ) ??
					(entry.Index == 0 ? Find( x => x.ClassName == "DefaultMaterialGroup" ) : null);

			case EntryKind.Material:
			case EntryKind.DrawCall:
				return FindSource( nodes, entry.Parent );

			case EntryKind.Mesh:
				{
					var name = ((MeshData)entry.Data).Name;
					return Find( x => x.ClassName.StartsWith( "RenderMesh", StringComparison.Ordinal ) && Same( x.Name, name ) ) ??
						Find( x => x.ClassName.StartsWith( "RenderMesh", StringComparison.Ordinal ) &&
							Same( System.IO.Path.GetFileNameWithoutExtension( ModelDocKv3Read.String( x, "filename" ) ), name ) );
				}

			case EntryKind.Bone:
				return Find( x => x.ClassName == "Bone" && Same( x.Name, entry.Title ) ) ??
					Find( x => x.ClassName == "BoneMarkup" && Same( ModelDocKv3Read.String( x, "target_bone" ), entry.Title ) );

			case EntryKind.Attachment:
				return Find( x => x.ClassName == "Attachment" && Same( x.Name, entry.Title ) );

			case EntryKind.Hitbox:
				{
					var box = (HitboxSet.Box)entry.Data;
					return Find( x => IsHitbox( x ) && Same( x.Name, box.Name ) ) ??
						Find( x => IsHitbox( x ) && Same( ModelDocKv3Read.String( x, "parent_bone" ), box.Bone?.Name ) );
				}

			case EntryKind.PhysicsBody:
				return PhysicsSources( nodes, ((PhysicsBody)entry.Data).BoneName ).FirstOrDefault();

			case EntryKind.PhysicsShape:
				{
					var sources = PhysicsSources( nodes, ((PhysicsBody)entry.Parent.Data).BoneName ).ToList();
					var sameKind = sources.Where( x => ShapeMatches( x, (PhysicsBody.Part)entry.Data ) ).ToList();
					return entry.Index < sameKind.Count ? sameKind[entry.Index] : sameKind.FirstOrDefault() ?? sources.FirstOrDefault();
				}

			case EntryKind.PhysicsJoint:
				{
					var joint = (JointInfo)entry.Data;
					return Find( x => x.ClassName.StartsWith( "PhysicsJoint", StringComparison.Ordinal ) && x.ClassName != "PhysicsJointList" &&
						Same( ModelDocKv3Read.String( x, "parent_body" ), joint.Body1?.BoneName ) && Same( ModelDocKv3Read.String( x, "child_body" ), joint.Body2?.BoneName ) );
				}

			case EntryKind.Morph:
				return Find( x => x.ClassName.StartsWith( "Morph", StringComparison.Ordinal ) && Same( x.Name, entry.Title ) );
		}

		return null;
	}

	private static bool IsHitbox( ModelDocNode node ) =>
		node.ClassName.StartsWith( "Hitbox", StringComparison.Ordinal ) && !node.ClassName.StartsWith( "HitboxSet", StringComparison.Ordinal );

	private static IEnumerable<ModelDocNode> PhysicsSources( List<ModelDocNode> nodes, string bone ) => nodes.Where( x =>
		(x.ClassName.StartsWith( "PhysicsShape", StringComparison.Ordinal ) || x.ClassName.StartsWith( "PhysicsHull", StringComparison.Ordinal ) ||
			x.ClassName.StartsWith( "PhysicsMesh", StringComparison.Ordinal )) &&
		!x.ClassName.EndsWith( "List", StringComparison.Ordinal ) && Same( ModelDocKv3Read.String( x, "parent_bone" ), bone ) );

	// Boxes and cylinders compile to hulls
	private static bool ShapeMatches( ModelDocNode node, PhysicsBody.Part shape ) => shape switch
	{
		PhysicsBody.SpherePart => node.ClassName == "PhysicsShapeSphere",
		PhysicsBody.CapsulePart => node.ClassName == "PhysicsShapeCapsule",
		PhysicsBody.HullPart => node.ClassName.Contains( "Hull", StringComparison.Ordinal ) || node.ClassName is "PhysicsShapeBox" or "PhysicsShapeCylinder",
		PhysicsBody.MeshPart => node.ClassName.Contains( "Mesh", StringComparison.Ordinal ),
		_ => false
	};

	private static bool Same( string a, string b ) =>
		string.Equals( a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase );

	private void BuildSummary( Model model )
	{
		_summary.DeleteChildren( true );

		if ( model is null )
		{
			AddSummaryRow( "", "No compiled model is loaded." );
			return;
		}

		var info = model.MeshInfo;
		var lodCount = Math.Max( 1, info?.LodCount ?? 1 );
		for ( var lod = 0; lod < lodCount; lod++ )
		{
			var meshes = LodMeshes( lod ).ToArray();
			var text = $"{Number( meshes.Sum( x => x.Triangles ) )} tris · {Number( meshes.Sum( x => x.Vertices ) )} verts · " +
				Plural( meshes.Sum( x => x.DrawCalls?.Length ?? 0 ), "draw", "draws" );
			if ( lodCount > 1 && info?.LodSwitchDistances is { } distances && lod < distances.Length )
				text += $" · {Decimal( distances[lod] )} units";
			AddSummaryRow( $"LOD {lod}", text );
		}

		var size = model.RenderBounds.Size;
		AddSummaryRow( "Model", $"{Plural( _meshes.Length, "mesh", "meshes" )} · {Plural( model.Materials.Length, "material", "materials" )} · " +
			$"{Decimal( size.x )} × {Decimal( size.y )} × {Decimal( size.z )}" );
		AddSummaryRow( "Skeleton", $"{Plural( model.Bones.AllBones.Count, "bone", "bones" )} · " +
			$"{Plural( model.Attachments.Count, "attachment", "attachments" )} · {Plural( model.HitboxSet.All.Count, "hitbox", "hitboxes" )}" );

		var physics = model.Physics;
		var bodies = physics?.Parts ?? [];
		var physicsText = $"{Plural( bodies.Count, "body", "bodies" )} · {Plural( bodies.Sum( x => x.Parts.Count ), "shape", "shapes" )} · " +
			Plural( physics?.Joints.Count ?? 0, "joint", "joints" );
		var mass = bodies.Sum( x => x.Mass );
		if ( mass > 0 )
			physicsText += $" · {Decimal( mass )} kg";
		AddSummaryRow( "Physics", physicsText );

		AddSummaryRow( "Groups", $"{Plural( model.Parts.Count, "body group", "body groups" )} · " +
			$"{Plural( model.MaterialGroupCount, "material group", "material groups" )} · {Plural( model.MorphCount, "morph", "morphs" )}" );
	}

	private void AddSummaryRow( string key, string value )
	{
		var row = _summary.Add.Panel( "summary-row" );
		if ( key.Length > 0 )
			row.Add.Label( key, "summary-key" );
		row.AddChild( new PanelLabel( value, "summary-value" ) { Tooltip = value } );
	}

	// A mesh with no LOD bits set is drawn at every LOD
	private IEnumerable<MeshData> LodMeshes( int lod ) =>
		_meshes.Where( x => x.LodMask == 0 || (x.LodMask & (1 << lod)) != 0 );

	private List<Entry> BuildEntries( Model model )
	{
		var roots = new List<Entry>();
		foreach ( var category in new[]
		{
			BodyGroups( model ),
			MaterialGroups( model ),
			Meshes( model ),
			Bones( model ),
			Attachments( model ),
			Hitboxes( model ),
			PhysicsBodies( model ),
			PhysicsJoints( model ),
			Morphs( model )
		} )
		{
			if ( category.Children.Count > 0 )
				roots.Add( category );
		}

		return roots;
	}

	private static Entry Category( string key, string title, string icon, string sourceList, int count ) => new()
	{
		Kind = EntryKind.Category,
		Key = $"category/{key}",
		Title = title,
		Detail = Number( count ),
		Icon = icon,
		Data = sourceList,
		DefaultOpen = true
	};

	private Entry BodyGroups( Model model )
	{
		var parts = model.Parts.All;
		var category = Category( "bodygroups", "Body Groups", "preview_outliner_body_group_list", "BodyGroupList", parts.Count );

		foreach ( var part in parts )
		{
			var group = category.Add( new Entry
			{
				Kind = EntryKind.BodyGroup,
				Key = $"bodygroups/{part.Name}",
				Title = part.Name,
				Detail = Plural( part.Choices.Count, "choice", "choices" ),
				Icon = "outliner_icon_body_group",
				Data = part,
				DefaultOpen = true
			} );

			for ( var index = 0; index < part.Choices.Count; index++ )
			{
				var choice = part.Choices[index];
				var meshes = LodMeshes( 0 ).Where( x => (x.MeshGroupMask & choice.Mask) != 0 ).ToArray();
				group.Add( new Entry
				{
					Kind = EntryKind.BodyGroupChoice,
					Key = $"bodygroups/{part.Name}/{index}",
					Title = string.IsNullOrWhiteSpace( choice.Name ) ? $"Choice {index}" : choice.Name,
					Detail = meshes.Length == 0 ? "empty" : $"{Plural( meshes.Length, "mesh", "meshes" )} · {Number( meshes.Sum( x => x.Triangles ) )} tris",
					Icon = "preview_outliner_body_group_choice",
					Data = choice,
					Index = index,
					Tooltip = "Click to show this choice in the preview"
				} );
			}
		}

		return category;
	}

	private static Entry MaterialGroups( Model model )
	{
		var count = model.MaterialGroupCount;
		var category = Category( "materialgroups", "Material Groups", "preview_outliner_material_group_list", "MaterialGroupList", count );
		var defaults = count > 0 ? model.GetMaterials( 0 ).ToArray() : [];

		for ( var index = 0; index < count; index++ )
		{
			var name = model.GetMaterialGroupName( index );
			var materials = model.GetMaterials( index ).ToArray();
			var replaced = materials.Select( ( x, i ) => index > 0 && (i >= defaults.Length || !Same( x?.Name, defaults[i]?.Name )) ).ToArray();
			var changes = replaced.Count( x => x );

			var group = category.Add( new Entry
			{
				Kind = EntryKind.MaterialGroup,
				Key = $"materialgroups/{name}",
				Title = name,
				Detail = index == 0 ? $"default · {Plural( materials.Length, "material", "materials" )}"
					: changes == 0 ? "same as default" : $"{changes} of {Plural( materials.Length, "material", "materials" )} replaced",
				Icon = "preview_outliner_material_group",
				Data = name,
				Index = index,
				Tooltip = "Click to preview this material group"
			} );

			for ( var slot = 0; slot < materials.Length; slot++ )
			{
				group.Add( new Entry
				{
					Kind = EntryKind.Material,
					Key = $"materialgroups/{name}/{slot}",
					Title = MaterialTitle( materials[slot] ),
					Detail = replaced[slot] && slot < defaults.Length ? $"replaces {MaterialTitle( defaults[slot] )}" : "",
					Icon = "preview_outliner_material",
					Dim = index > 0 && !replaced[slot],
					Tooltip = materials[slot]?.Name
				} );
			}
		}

		return category;
	}

	private Entry Meshes( Model model )
	{
		var category = Category( "meshes", "Meshes", "preview_outliner_mesh_list", "RenderMeshList", _meshes.Length );
		var lodCount = Math.Max( 1, model.MeshInfo?.LodCount ?? 1 );

		for ( var index = 0; index < _meshes.Length; index++ )
		{
			var data = _meshes[index];
			var lods = Enumerable.Range( 0, lodCount ).Where( x => data.LodMask == 0 || (data.LodMask & (1 << x)) != 0 ).ToArray();
			var detail = $"{Number( data.Triangles )} tris · {Number( data.Vertices )} verts";
			if ( lodCount > 1 )
				detail += lods.Length == lodCount ? " · all LODs" : $" · LOD {string.Join( ", ", lods )}";

			var mesh = category.Add( new Entry
			{
				Kind = EntryKind.Mesh,
				Key = $"meshes/{index}",
				Title = string.IsNullOrWhiteSpace( data.Name ) ? $"Mesh {index}" : data.Name,
				Detail = detail,
				Icon = "outliner_icon_rendermesh",
				Data = data
			} );

			var drawCalls = data.DrawCalls ?? [];
			for ( var draw = 0; draw < drawCalls.Length; draw++ )
			{
				mesh.Add( new Entry
				{
					Kind = EntryKind.DrawCall,
					Key = $"meshes/{index}/{draw}",
					Title = MaterialTitle( drawCalls[draw].Material ),
					Detail = $"{Number( drawCalls[draw].Indices / 3 )} tris" + (drawCalls[draw].AlphaBlended ? " · translucent" : ""),
					Icon = "preview_outliner_material",
					Tooltip = drawCalls[draw].Material?.Name
				} );
			}
		}

		return category;
	}

	private static Entry Bones( Model model )
	{
		var bones = model.Bones.AllBones;
		var category = Category( "bones", "Bones", "preview_outliner_skeleton", "Skeleton", bones.Count );

		var uses = new Dictionary<string, List<(string One, string Many)>>( StringComparer.OrdinalIgnoreCase );
		void Use( string bone, string one, string many )
		{
			if ( string.IsNullOrWhiteSpace( bone ) )
				return;
			if ( !uses.TryGetValue( bone, out var list ) )
				uses[bone] = list = [];
			list.Add( (one, many) );
		}

		foreach ( var attachment in model.Attachments.All )
			Use( attachment.Bone?.Name, "attachment", "attachments" );
		foreach ( var box in model.HitboxSet.All )
			Use( box.Bone?.Name, "hitbox", "hitboxes" );
		foreach ( var body in model.Physics?.Parts ?? [] )
			Use( body.BoneName, "physics", "physics bodies" );

		void Add( Entry parent, BoneCollection.Bone bone )
		{
			var used = EditorUtility.IsBoneUsed( model, bone.Index );
			var parts = uses.TryGetValue( bone.Name, out var list )
				? list.GroupBy( x => x ).Select( x => x.Count() == 1 ? x.Key.One : Plural( x.Count(), x.Key.One, x.Key.Many ) ).ToList()
				: [];
			if ( !used )
				parts.Insert( 0, "unused" );

			var entry = parent.Add( new Entry
			{
				Kind = EntryKind.Bone,
				Key = $"bones/{bone.Name}",
				Title = bone.Name,
				Detail = string.Join( " · ", parts ),
				Icon = "preview_outliner_bone",
				Data = bone,
				Dim = !used,
				DefaultOpen = bone.Parent is null
			} );

			foreach ( var child in bone.Children )
				Add( entry, child );
		}

		foreach ( var root in bones.Where( x => x.Parent is null ) )
			Add( category, root );

		return category;
	}

	private static Entry Attachments( Model model )
	{
		var attachments = model.Attachments.All;
		var category = Category( "attachments", "Attachments", "preview_outliner_attachment_list", "AttachmentList", attachments.Count );

		foreach ( var attachment in attachments )
		{
			category.Add( new Entry
			{
				Kind = EntryKind.Attachment,
				Key = $"attachments/{attachment.Name}",
				Title = attachment.Name,
				Detail = attachment.Bone?.Name ?? "model",
				Icon = "preview_outliner_attachment",
				Data = attachment
			} );
		}

		return category;
	}

	private static Entry Hitboxes( Model model )
	{
		var boxes = model.HitboxSet.All;
		var category = Category( "hitboxes", "Hitboxes", "preview_outliner_hitbox_set", "HitboxSetList", boxes.Count );

		for ( var index = 0; index < boxes.Count; index++ )
		{
			var box = boxes[index];
			var parts = new List<string> { box.Bone?.Name ?? "model", ShapeName( box.Shape ) };
			if ( !string.IsNullOrWhiteSpace( box.SurfaceName ) && !Same( box.SurfaceName, "default" ) )
				parts.Add( box.SurfaceName );

			var tags = box.Tags?.TryGetAll().ToArray() ?? [];
			category.Add( new Entry
			{
				Kind = EntryKind.Hitbox,
				Key = $"hitboxes/{index}:{box.Name}",
				Title = string.IsNullOrWhiteSpace( box.Name ) ? $"Hitbox {index}" : box.Name,
				Detail = string.Join( " · ", parts ),
				Icon = "preview_outliner_hitbox",
				Data = box,
				Tooltip = tags.Length > 0 ? $"Tags: {string.Join( ", ", tags )}" : null
			} );
		}

		return category;
	}

	private static string ShapeName( object shape ) => shape switch
	{
		Sphere => "sphere",
		Capsule => "capsule",
		Cone => "cylinder",
		_ => "box"
	};

	private static Entry PhysicsBodies( Model model )
	{
		var bodies = model.Physics?.Parts ?? [];
		var category = Category( "physics", "Physics Bodies", "preview_outliner_physics_body_list", "PhysicsShapeList", bodies.Count );

		for ( var index = 0; index < bodies.Count; index++ )
		{
			var body = bodies[index];
			var counts = new List<string>();
			if ( body.Hulls.Count > 0 ) counts.Add( Plural( body.Hulls.Count, "hull", "hulls" ) );
			if ( body.Spheres.Count > 0 ) counts.Add( Plural( body.Spheres.Count, "sphere", "spheres" ) );
			if ( body.Capsules.Count > 0 ) counts.Add( Plural( body.Capsules.Count, "capsule", "capsules" ) );
			if ( body.Meshes.Count > 0 ) counts.Add( Plural( body.Meshes.Count, "mesh", "meshes" ) );
			if ( body.Mass > 0 ) counts.Add( $"{Decimal( body.Mass )} kg" );

			var entry = category.Add( new Entry
			{
				Kind = EntryKind.PhysicsBody,
				Key = $"physics/{index}:{body.BoneName}",
				Title = string.IsNullOrWhiteSpace( body.BoneName ) ? "Static" : body.BoneName,
				Detail = string.Join( " · ", counts ),
				Icon = "preview_outliner_physics_body",
				Data = body
			} );

			var kinds = new Dictionary<Type, int>();
			for ( var shapeIndex = 0; shapeIndex < body.Parts.Count; shapeIndex++ )
			{
				var shape = body.Parts[shapeIndex];
				var ofKind = kinds.GetValueOrDefault( shape.GetType() );
				kinds[shape.GetType()] = ofKind + 1;

				var (title, icon, detail) = shape switch
				{
					PhysicsBody.SpherePart sphere => ("Sphere", "preview_outliner_physics_sphere", $"r {Decimal( sphere.Sphere.Radius )}"),
					PhysicsBody.CapsulePart capsule => ("Capsule", "preview_outliner_physics_capsule",
						$"r {Decimal( capsule.Capsule.Radius )} · {Decimal( capsule.Capsule.CenterA.Distance( capsule.Capsule.CenterB ) )} long"),
					PhysicsBody.HullPart hull => ("Hull", "preview_outliner_physics_hull", Plural( hull.GetPoints().Count(), "point", "points" )),
					PhysicsBody.MeshPart mesh => ("Mesh", "preview_outliner_physics_mesh", $"{Number( mesh.GetIndices().Length / 3 )} tris"),
					_ => ("Shape", "preview_outliner_physics_hull", "")
				};

				var surface = shape.Surface?.ResourceName;
				if ( !string.IsNullOrWhiteSpace( surface ) && !Same( surface, "default" ) )
					detail += $" · {surface}";

				entry.Add( new Entry
				{
					Kind = EntryKind.PhysicsShape,
					Key = $"physics/{index}:{body.BoneName}/{shapeIndex}",
					Title = title,
					Detail = detail,
					Icon = icon,
					Data = shape,
					Index = ofKind
				} );
			}
		}

		return category;
	}

	private static Entry PhysicsJoints( Model model )
	{
		var bodies = model.Physics?.Parts ?? [];
		var joints = model.Physics?.Joints ?? [];
		var category = Category( "joints", "Physics Joints", "preview_outliner_physics_joint_list", "PhysicsJointList", joints.Count );

		for ( var index = 0; index < joints.Count; index++ )
		{
			var joint = joints[index];
			var body1 = joint.Body1 >= 0 && joint.Body1 < bodies.Count ? bodies[joint.Body1] : null;
			var body2 = joint.Body2 >= 0 && joint.Body2 < bodies.Count ? bodies[joint.Body2] : null;

			var parts = new List<string> { joint.Type.ToString() };
			if ( joint.Type == PhysicsGroupDescription.JointType.Hinge && joint.EnableTwistLimit )
				parts.Add( $"{Decimal( joint.TwistMin )}° to {Decimal( joint.TwistMax )}°" );
			if ( joint.Type == PhysicsGroupDescription.JointType.Ball && joint.EnableSwingLimit )
				parts.Add( $"swing {Decimal( joint.SwingMax )}°" );
			if ( joint.Type == PhysicsGroupDescription.JointType.Ball && joint.EnableTwistLimit )
				parts.Add( $"twist {Decimal( joint.TwistMin )}° to {Decimal( joint.TwistMax )}°" );
			if ( joint.Type == PhysicsGroupDescription.JointType.Slider && joint.EnableLinearLimit )
				parts.Add( $"{Decimal( joint.LinearMin )} to {Decimal( joint.LinearMax )}" );
			if ( joint.EnableCollision )
				parts.Add( "collides" );

			category.Add( new Entry
			{
				Kind = EntryKind.PhysicsJoint,
				Key = $"joints/{index}",
				Title = $"{BodyName( body1 )} → {BodyName( body2 )}",
				Detail = string.Join( " · ", parts ),
				Icon = joint.Type switch
				{
					PhysicsGroupDescription.JointType.Hinge => "preview_outliner_physics_joint_revolute",
					PhysicsGroupDescription.JointType.Slider => "preview_outliner_physics_joint_prismatic",
					PhysicsGroupDescription.JointType.Fixed => "preview_outliner_physics_joint_weld",
					_ => "preview_outliner_physics_joint_spherical"
				},
				Data = new JointInfo( joint, body1, body2 )
			} );
		}

		return category;
	}

	private static string BodyName( PhysicsBody body ) =>
		body is null ? "?" : string.IsNullOrWhiteSpace( body.BoneName ) ? "static" : body.BoneName;

	private static Entry Morphs( Model model )
	{
		var morphs = model.Morphs;
		var count = morphs?.Count ?? 0;
		var category = Category( "morphs", "Morphs", "preview_outliner_morph_control_list", "MorphControlList", count );

		for ( var index = 0; index < count; index++ )
		{
			var name = morphs.GetName( index );
			if ( string.IsNullOrWhiteSpace( name ) )
				continue;

			category.Add( new Entry
			{
				Kind = EntryKind.Morph,
				Key = $"morphs/{name}",
				Title = name,
				Icon = "preview_outliner_morph_controller"
			} );
		}

		return category;
	}

	private static string MaterialTitle( Material material ) =>
		material is null ? "(none)" : System.IO.Path.GetFileNameWithoutExtension( material.Name ?? "" );

	private static string Number( int value ) => value.ToString( "N0", CultureInfo.InvariantCulture );

	private static string Decimal( float value ) => value.ToString( "0.##", CultureInfo.InvariantCulture );

	private static string Plural( int count, string one, string many ) => $"{Number( count )} {(count == 1 ? one : many)}";

	private void DrawHighlight()
	{
		if ( !IsVisible || _listedModel is not { IsError: false } model || model != _preview.PreviewModel ||
			_preview.PreviewSceneModel is not { } sceneModel )
			return;

		Gizmo.Draw.LineThickness = 2;

		if ( _hovered is not null && _hovered != _selected )
			DrawEntry( model, sceneModel, _hovered, Color.Yellow.WithAlpha( 0.45f ) );

		if ( _selected is not null )
			DrawEntry( model, sceneModel, _selected, Color.Yellow );
	}

	private void DrawEntry( Model model, SceneModel sceneModel, Entry entry, Color color )
	{
		Gizmo.Draw.Color = color;
		var size = Math.Max( 0.5f, model.RenderBounds.Size.Length * 0.01f );

		switch ( entry.Kind )
		{
			case EntryKind.Bone when entry.Data is BoneCollection.Bone bone:
				{
					var world = sceneModel.GetBoneWorldTransform( bone.Index );
					if ( bone.Parent is { } parent )
						Gizmo.Draw.Line( sceneModel.GetBoneWorldTransform( parent.Index ).Position, world.Position );

					Gizmo.Draw.Color = color.WithAlpha( color.a * 0.5f );
					foreach ( var child in bone.Children )
						Gizmo.Draw.Line( world.Position, sceneModel.GetBoneWorldTransform( child.Index ).Position );

					Gizmo.Draw.Color = color;
					Gizmo.Draw.LineSphere( world.Position, size, 8 );
					ModelDocPreview.DrawAxes( world, size * 4 );
					DrawLabel( bone.Name, world.Position, color );
					break;
				}

			case EntryKind.Attachment when entry.Data is ModelAttachments.Attachment attachment:
				{
					var parent = attachment.Bone is null ? sceneModel.Transform : sceneModel.GetBoneWorldTransform( attachment.Bone.Index );
					var world = parent.ToWorld( attachment.LocalTransform );

					Gizmo.Draw.Color = color.WithAlpha( color.a * 0.5f );
					Gizmo.Draw.Line( parent.Position, world.Position );
					Gizmo.Draw.Color = color;
					Gizmo.Draw.LineSphere( world.Position, size * 0.75f, 8 );
					ModelDocPreview.DrawAxes( world, size * 6 );
					DrawLabel( attachment.Name, world.Position, color );
					break;
				}

			case EntryKind.Hitbox when entry.Data is HitboxSet.Box box:
				{
					var tx = box.Bone is null ? sceneModel.Transform : sceneModel.GetBoneWorldTransform( box.Bone.Index );
					using ( Gizmo.Scope( "Hitbox", tx ) )
					{
						Gizmo.Draw.Color = color;
						switch ( box.Shape )
						{
							case BBox bounds: Gizmo.Draw.LineBBox( bounds ); break;
							case Sphere sphere: Gizmo.Draw.LineSphere( sphere ); break;
							case Capsule capsule: Gizmo.Draw.LineCapsule( capsule ); break;
							case Cone cone: Gizmo.Draw.LineCylinder( cone.CenterA, cone.CenterB, cone.RadiusA, cone.RadiusB, 12 ); break;
						}
					}

					var center = box.Shape switch
					{
						BBox bounds => bounds.Center,
						Sphere sphere => sphere.Center,
						Capsule capsule => (capsule.CenterA + capsule.CenterB) * 0.5f,
						Cone cone => (cone.CenterA + cone.CenterB) * 0.5f,
						_ => Vector3.Zero
					};
					DrawLabel( entry.Title, tx.PointToWorld( center ), color );
					break;
				}

			case EntryKind.PhysicsBody when entry.Data is PhysicsBody body:
				{
					var tx = BodyTransform( model, sceneModel, body );
					using ( Gizmo.Scope( "PhysicsBody", tx ) )
					{
						Gizmo.Draw.Color = color;
						foreach ( var shape in body.Parts )
							DrawShape( shape );
					}

					DrawLabel( entry.Title, tx.Position, color );
					break;
				}

			case EntryKind.PhysicsShape when entry.Data is PhysicsBody.Part shape && entry.Parent?.Data is PhysicsBody body:
				{
					using ( Gizmo.Scope( "PhysicsShape", BodyTransform( model, sceneModel, body ) ) )
					{
						Gizmo.Draw.Color = color;
						DrawShape( shape );
					}

					break;
				}

			case EntryKind.PhysicsJoint when entry.Data is JointInfo { Body1: { } body1, Body2: { } body2 } joint:
				{
					var parent = BodyTransform( model, sceneModel, body1 );
					var child = BodyTransform( model, sceneModel, body2 );
					var frame = parent.ToWorld( joint.Joint.Frame1 );

					Gizmo.Draw.Color = color.WithAlpha( color.a * 0.5f );
					Gizmo.Draw.Line( parent.Position, frame.Position );
					Gizmo.Draw.Line( frame.Position, child.Position );
					Gizmo.Draw.Color = color;
					Gizmo.Draw.LineSphere( frame.Position, size, 8 );
					ModelDocPreview.DrawAxes( frame, size * 5 );
					DrawLabel( entry.Title, frame.Position, color );
					break;
				}

			case EntryKind.Mesh when entry.Data is MeshData mesh:
				DrawMeshBounds( sceneModel, [mesh], color );
				break;

			case EntryKind.DrawCall when entry.Parent?.Data is MeshData mesh:
				DrawMeshBounds( sceneModel, [mesh], color );
				break;

			case EntryKind.BodyGroup when entry.Data is Model.BodyPart part:
				DrawMeshBounds( sceneModel, LodMeshes( 0 ).Where( x => (x.MeshGroupMask & part.Mask) != 0 ), color );
				break;

			case EntryKind.BodyGroupChoice when entry.Data is Model.BodyPart.Choice choice:
				DrawMeshBounds( sceneModel, LodMeshes( 0 ).Where( x => (x.MeshGroupMask & choice.Mask) != 0 ), color );
				break;
		}
	}

	// Bone bodies follow the animated bone. Static bodies sit at their own transform in model space.
	private static Transform BodyTransform( Model model, SceneModel sceneModel, PhysicsBody body )
	{
		var bone = string.IsNullOrEmpty( body.BoneName ) ? null : model.Bones.GetBone( (StringToken)body.BoneName );
		return bone is null ? sceneModel.Transform.ToWorld( body.Transform ) : sceneModel.GetBoneWorldTransform( bone.Index );
	}

	private static void DrawShape( PhysicsBody.Part shape )
	{
		switch ( shape )
		{
			case PhysicsBody.SpherePart sphere: Gizmo.Draw.LineSphere( sphere.Sphere ); break;
			case PhysicsBody.CapsulePart capsule: Gizmo.Draw.LineCapsule( capsule.Capsule ); break;
			case PhysicsBody.HullPart hull: Gizmo.Draw.Lines( hull.GetLines().ToList() ); break;
			case PhysicsBody.MeshPart mesh: Gizmo.Draw.LineBBox( mesh.Bounds ); break;
		}
	}

	private static void DrawMeshBounds( SceneModel sceneModel, IEnumerable<MeshData> meshes, Color color )
	{
		using var scope = Gizmo.Scope( "MeshBounds", sceneModel.Transform );
		Gizmo.Draw.Color = color;
		foreach ( var mesh in meshes )
			Gizmo.Draw.LineBBox( new BBox( mesh.BoundsMin, mesh.BoundsMax ) );
	}

	private static void DrawLabel( string text, Vector3 position, Color color )
	{
		Gizmo.Draw.Color = color;
		Gizmo.Draw.ScreenText( text, position, new Vector2( 8, -8 ), size: 12 );
	}

	private enum EntryKind
	{
		Category,
		BodyGroup,
		BodyGroupChoice,
		MaterialGroup,
		Material,
		Mesh,
		DrawCall,
		Bone,
		Attachment,
		Hitbox,
		PhysicsBody,
		PhysicsShape,
		PhysicsJoint,
		Morph
	}

	private sealed record JointInfo( PhysicsGroupDescription.Joint Joint, PhysicsBody Body1, PhysicsBody Body2 );

	// Built once per compiled model; the tree only filters and wraps them
	private sealed class Entry
	{
		public EntryKind Kind { get; init; }
		public string Key { get; init; }
		public string Title { get; init; } = "";
		public string Detail { get; init; } = "";
		public string Icon { get; init; }
		public object Data { get; init; }
		public int Index { get; init; }
		public bool Dim { get; init; }
		public bool DefaultOpen { get; init; }
		public string Tooltip { get; init; }
		public Entry Parent { get; private set; }
		public List<Entry> Children { get; } = [];

		public Entry Add( Entry child )
		{
			child.Parent = this;
			Children.Add( child );
			return child;
		}
	}

	private sealed class KeyComparer : IEqualityComparer<Entry>
	{
		public bool Equals( Entry a, Entry b ) => ReferenceEquals( a, b ) || (a is not null && b is not null && a.Key == b.Key);
		public int GetHashCode( Entry entry ) => entry.Key?.GetHashCode() ?? 0;
	}
}
