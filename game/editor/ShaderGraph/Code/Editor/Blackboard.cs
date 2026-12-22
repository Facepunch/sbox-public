using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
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
		private List<GraphDocument.NamedParameter> parameters;
		private readonly UI.TextEntry filter;
		private readonly UI.Button add;
		private GraphPage Page => host.Current;
		private long revision = -1;

		internal void ChangeDocument()
		{
			revision = -1;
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
			entries = AddChild( new UI.VirtualList { ItemHeight = 29, OnCreateCell = BuildRow } );
			entries.AddClass( "entries" );
			filter.OnTextEdited = _ => { entries.ScrollOffset = Vector2.Zero; Refresh(); };
			empty = Add.Label( "", "empty" );
		}

		public override void Tick()
		{
			base.Tick();
			if ( !IsVisible ) return;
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
				foreach ( var kind in new[] { "Float", "Float2", "Float3", "Float4", "Color", "Boolean", "Branch" } )
					Option( kind );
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
			var rows = new List<object>( parameters.Count );
			var query = filter.Text?.Trim() ?? "";
			string section = null;
			foreach ( var item in parameters )
			{
				var group = string.IsNullOrEmpty( item.Group ) ? item.Binding : item.Group;
				if ( !Matches( item.Name ) && !Matches( item.Key ) && !Matches( group ) ) continue;
				if ( group != section ) rows.Add( section = group );
				rows.Add( item );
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
			if ( data is string section )
			{
				row.AddClass( "section" );
				row.Add.Label( section ).Tooltip = section;
				return;
			}
			var item = (GraphDocument.NamedParameter)data;
			row.AddClass( "entry" );
			var type = NodeCatalog.Find( item.Kind );
			var button = row.AddChild( new Declaration( host, item, type?.Icon ?? "input", () =>
			{
				Page?.FocusNode( item.Node );
				host.ShowDock( "properties" );
			} ) );
			row.Add.Label( item.Kind switch
			{
				"Branch" => "Switch", "TextureSampler" => "Texture", _ => type?.DisplayName ?? "Input"
			}, "kind" );
			if ( button.WantsDrag )
				row.AddChild( new UI.Button( "", "add_link", "flatbutton", () => Page?.PlaceReference( item.Node ) ) )
					.Tooltip = "Add a reference at the center of the canvas.";
		}

		private sealed class Declaration : UI.Button
		{
			private readonly ShaderGraphWindow host;
			private readonly string id;
			public override bool WantsDrag { get; }

			internal Declaration( ShaderGraphWindow host, GraphDocument.NamedParameter item, string icon, Action select )
				: base( item.Name, icon, "flatbutton declaration", select )
			{
				this.host = host;
				id = item.Node;
				WantsDrag = item.Kind != "SubgraphInput";
				Tooltip = $"Edit {item.Name} in Properties." + (WantsDrag ? " Drag onto the graph to add a reference." : "");
			}

			protected override void OnDragEnd( UI.DragEvent e )
			{
				e.StopPropagation();
				host.Current?.PlaceReference( id, e.ScreenPosition );
			}
		}
	}
}
