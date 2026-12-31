using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using Parameter = Editor.ShaderGraph.GraphDocument.NamedParameter;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	internal void CreateParameter( string kind ) => Run( () =>
	{
		var point = InsertionPoint( false );
		if ( kind == "SubgraphInput" ) AddPort( point, null );
		else Insert( "Add Parameter", () => document.AddParameter( kind, level, point ) );
	} );

	internal void PlaceReference( string id, Vector2? drop = null ) => Run( () =>
	{
		var point = InsertionPoint( false );
		if ( drop is {} screen )
		{
			var local = view.ScreenPositionToPanelPosition( screen );
			if ( !new Rect( Vector2.Zero, view.Box.Rect.Size ).IsInside( local ) ) return;
			point = view.ScreenToCanvas( local );
		}
		Insert( "Add Parameter Reference", () => document.AddReference( id, level, point ) );
	} );
}

public sealed partial class ShaderGraphWindow
{
	/// <summary>Browse declarations in this document without compiling it or scanning other files.</summary>
	[StyleSheet.Inline( "shadergraph-blackboard", """
		.sg-blackboard { flex-direction: column; flex-grow: 1; min-height: 0; }
		.sg-blackboard .textentry { flex-grow: 1; flex-shrink: 1; min-width: 0; }
		.sg-blackboard .textentry .content-label.placeholder { color: #a7aeb8; opacity: 1; }
		.sg-blackboard .entry .button { text-transform: none; letter-spacing: 0; font-weight: 500; border: 0; background-color: transparent; }
		.sg-blackboard .entry .button:hover { background-color: #414748; }
		.sg-blackboard .entries { flex-grow: 1; flex-direction: column; overflow-y: scroll; padding: 0 8px 8px; }
		.sg-blackboard .section { align-items: center; padding: 0 6px; color: #b0bfba; font-weight: 600; font-size: 11px; }
		.sg-blackboard .section .iconpanel { font-size: 15px; margin-right: 4px; }
		.sg-blackboard .section.movable { cursor: grab; }
		.sg-blackboard .section.movable:hover { background-color: #414748; }
		.sg-blackboard .insertion { position: absolute; left: 8px; right: 8px; height: 2px; background-color: #80baff; pointer-events: none; }
		.sg-blackboard .entry { flex-shrink: 0; align-items: center; height: 29px; }
		.sg-blackboard .declaration { flex-grow: 1; flex-shrink: 1; justify-content: flex-start; overflow: hidden; }
		.sg-blackboard .button-right-column { flex-shrink: 1; }
		.sg-blackboard .button-text, .sg-blackboard .section .label { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
		.sg-blackboard .kind { margin: 0 8px; font-size: 11px; color: #b0bfba; }
		.sg-blackboard .empty { padding: 12px 6px; color: #b0bfba; }
		""" )]
	private sealed class Blackboard : Panel
	{
		private readonly ShaderGraphWindow host;
		private readonly UI.VirtualList entries;
		private readonly UI.Label empty;
		private sealed record Row( Parameter Item, bool Header = false, bool? Collapsed = null );
		private readonly HashSet<string> collapsed = new( StringComparer.OrdinalIgnoreCase );
		private readonly List<Row> rows = new();
		private List<Parameter> parameters;
		private readonly Panel insertion;
		private Row dragged;
		private readonly UI.TextEntry filter;
		private readonly UI.Button add;
		private GraphPage Page => host.Current;
		private long revision = -1;

		internal void ChangeDocument()
		{
			CancelDrag();
			revision = -1;
			collapsed.Clear();
			parameters = null;
			filter.Text = "";
			entries.ScrollOffset = Vector2.Zero;
			entries.Clear();
		}

		internal Blackboard( ShaderGraphWindow host )
		{
			this.host = host;
			AddClass( "sg-blackboard" );
			var tools = AddChild<UI.Toolbar>();
			filter = tools.AddChild( new UI.TextEntry { Icon = "search", Placeholder = "Filter parameters" } );
			var menu = new UI.Menu();
			menu.AboutToShow += Populate;
			add = tools.AddMenu( "Add", "add", menu );
			add.Tooltip = "Create a named parameter in the current graph.";
			entries = AddChild( new UI.VirtualList { ItemHeight = 29, OnCreateCell = BuildRow, CanDragScroll = false } );
			entries.AddClass( "entries" );
			filter.OnTextEdited = _ => { entries.ScrollOffset = Vector2.Zero; Refresh(); };
			empty = Add.Label( "", "empty" );
			insertion = Add.Panel( "insertion" );
			CancelDrag();
		}

		public override void Tick()
		{
			base.Tick();
			if ( !IsVisible ) return;
			if ( dragged != null ) PreviewDrop();
			if ( parameters != null && revision == (Page?.Document.ParameterRevision ?? -1) ) return;
			revision = Page?.Document.ParameterRevision ?? -1;
			parameters = Page?.Document.NamedParameters() ?? [];
			add.Disabled = filter.Disabled = Page == null;
			Refresh();
		}

		private void Populate( UI.Menu menu )
		{
			menu.Clear();
			if ( Page == null ) return;
			if ( Page.IsFunction )
				menu.AddOption( "Function Input", "input", () => Create( "SubgraphInput" ) ).Enabled = Page.Level == null;
			else
				foreach ( var kind in new[] { "Float", "Float2", "Float3", "Float4", "Int", "Int2", "Int3", "Color", "Boolean", "Branch" } )
					Option( kind );
			if ( Page.Document.HasSurfaceSettings ) Option( "MultiSwitch" );
			Option( "TextureSampler" );
			Option( "TextureCube" );
			Option( "Texture3D" );
			Option( "Texture2DArray" );

			void Option( string kind )
			{
				var type = NodeCatalog.Find( kind );
				menu.AddOption( kind == "Branch" ? "Switch" : type.DisplayName, type.Icon, () => Create( kind ) );
			}
			void Create( string kind )
			{
				Page?.CreateParameter( kind );
				host.ShowDock( "properties" );
			}
		}

		private void Refresh()
		{
			if ( parameters == null ) return;
			CancelDrag();
			rows.Clear();
			var query = filter.Text?.Trim() ?? "";
			Row section = null;
			foreach ( var item in parameters )
			{
				var group = string.IsNullOrEmpty( item.Group ) ? item.Binding : item.Group;
				if ( !Matches( item.Name ) && !Matches( item.Key ) && !Matches( group ) ) continue;
				if ( section == null || !item.InSameSection( section.Item ) )
				{
					var canFold = item.Group != null && query.Length == 0;
					section = new( item, Header: true, Collapsed: canFold ? collapsed.Contains( item.Group ) : null );
					rows.Add( section );
				}
				if ( section.Collapsed != true ) rows.Add( new( item ) );
			}
			entries.SetItems( rows );
			entries.Style.Display = rows.Count == 0 ? DisplayMode.None : DisplayMode.Flex;
			empty.Style.Display = rows.Count == 0 && Page != null ? DisplayMode.Flex : DisplayMode.None;
			empty.Text = query.Length > 0 ? "No matching parameters." :
				"Use Add or give a constant, switch or texture a name in Properties.";

			bool Matches( string text ) => text?.Contains( query, StringComparison.OrdinalIgnoreCase ) == true;
		}

		private void BuildRow( Panel row, object data )
		{
			var (item, header, folded) = (Row)data;
			if ( header )
			{
				row.AddClass( "section" );
				if ( folded is bool isCollapsed )
				{
					row.AddClass( "movable" );
					row.Add.Icon( isCollapsed ? "chevron_right" : "expand_more" );
					row.Tooltip = "Click to collapse or expand. Drag to reorder material groups.";
					row.AddEventListener( "onclick", () =>
					{
						if ( !collapsed.Remove( item.Group ) ) collapsed.Add( item.Group );
						Refresh();
					} );
				}
				row.Add.Label( item.Group ?? item.Binding );
				return;
			}
			row.AddClass( "entry" );
			var type = NodeCatalog.Find( item.Kind );
			var button = row.AddChild( new UI.Button( item.Name, type?.Icon ?? "input", "flatbutton declaration", () =>
			{
				Page?.FocusNode( item.Node );
				host.ShowDock( "properties" );
			} ) );
			row.Add.Label( item.Kind switch
			{
				"Branch" => "Switch", "TextureSampler" => "Texture", _ => type?.DisplayName ?? "Input"
			}, "kind" );
			button.Tooltip = $"Edit {item.Name} in Properties. Drag to reorder." +
				(item.Kind == "SubgraphInput" ? "" : " Drag onto the graph to add a reference.");
			if ( item.Kind != "SubgraphInput" )
				row.AddChild( new UI.Button( "", "add_link", "flatbutton", () => Page?.PlaceReference( item.Node ) ) )
					.Tooltip = "Add a reference at the center of the canvas.";
		}

		// Capture on the list owner so scrolling can recycle the original row during a drag.
		public override bool WantsDrag => entries?.HasHovered == true;

		private float RowAt( Vector2 point ) =>
			(point.y - entries.Box.RectInner.Top + entries.ScrollOffset.y) * ScaleFromScreen / entries.ItemHeight;

		protected override void OnDragStart( UI.DragEvent e )
		{
			if ( e.Target != this || !entries.Box.Rect.IsInside( e.ScreenGrabPosition ) ) return;
			var index = (int)MathF.Floor( RowAt( e.ScreenGrabPosition ) );
			if ( index < 0 || index >= rows.Count ) return;
			var row = rows[index];
			if ( row.Header && row.Collapsed == null ) return;
			dragged = row;
			e.StopPropagation();
		}

		private void PreviewDrop()
		{
			var point = PanelPositionToScreenPosition( MousePosition );
			var bounds = entries.Box.Rect;
			if ( bounds.IsInside( point ) )
			{
				var edge = 24 * ScaleToScreen;
				var speed = Math.Max( 0, point.y - bounds.Bottom + edge ) - Math.Max( 0, bounds.Top + edge - point.y );
				if ( speed != 0 && entries.ScrollSize.y > 0 )
					entries.ScrollOffset = new Vector2( 0, Math.Clamp( entries.ScrollOffset.y + speed * 16 * RealTime.Delta, 0, entries.ScrollSize.y ) );
			}

			if ( FindDrop( point ) is not {} target )
			{
				insertion.Style.Display = DisplayMode.None;
				return;
			}

			var y = target.Line * entries.ItemHeight * ScaleToScreen + entries.Box.RectInner.Top - entries.ScrollOffset.y;
			insertion.Style.Display = y >= bounds.Top && y <= bounds.Bottom ? DisplayMode.Flex : DisplayMode.None;
			insertion.Style.Top = (y - Box.Rect.Top) * ScaleFromScreen - 1;
		}

		private (Parameter Item, bool After, int Line)? FindDrop( Vector2 point )
		{
			if ( !entries.Box.Rect.IsInside( point ) ) return null;
			var position = RowAt( point );
			var index = Math.Clamp( (int)position, 0, rows.Count - 1 );
			var (target, header, _) = rows[index];
			if ( target.Binding != dragged.Item.Binding ) return null;

			if ( dragged.Header )
			{
				if ( dragged.Item.InSameSection( target ) ) return null;
				var first = index;
				while ( !rows[first].Header ) first--;
				var end = index + 1;
				while ( end < rows.Count && !rows[end].Header ) end++;
				var below = position >= (first + end) * 0.5f;
				return (rows[first].Item, below, below ? end : first);
			}

			if ( header ) return (target, false, index + 1);
			if ( target == dragged.Item ) return null;
			var after = position >= index + 0.5f;
			return (target, after, after ? index + 1 : index);
		}

		protected override void OnDragEnd( UI.DragEvent e )
		{
			if ( dragged == null ) return;
			e.StopPropagation();
			var source = dragged;
			var drop = FindDrop( e.ScreenPosition );
			CancelDrag();
			if ( Page == null || revision != Page.Document.ParameterRevision ) return;
			if ( drop is {} target )
			{
				var doc = Page.Document;
				if ( source.Header )
					Page.Run( () => Page.Edit( "Move Parameter Group", () => doc.MoveParameterGroup( parameters, source.Item.Group, target.Item.Group, target.After ) ) );
				else
					Page.Run( () => Page.Edit( "Move Parameter", () => doc.MoveParameter( parameters, source.Item, target.Item, target.After ) ) );
			}
			else if ( !source.Header && source.Item.Kind != "SubgraphInput" && !Box.Rect.IsInside( e.ScreenPosition ) )
				Page.PlaceReference( source.Item.Node, e.ScreenPosition );
		}

		protected override void OnDragCancel( UI.DragEvent e ) => CancelDrag();

		private void CancelDrag()
		{
			dragged = null;
			insertion.Style.Display = DisplayMode.None;
		}
	}
}
