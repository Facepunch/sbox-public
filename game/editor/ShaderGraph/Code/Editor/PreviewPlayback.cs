using Sandbox;
using Sandbox.UI;
using Editor.Graphs;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>One clock per document. A scrub changes a uniform shared by the visible previews.</summary>
internal sealed class PreviewPlayback
{
	private long stamp = Stopwatch.GetTimestamp();
	private float offset;
	private float speed = 1;
	internal int Request { get; private set; }
	internal void Compile() => Request++;

	[Property, Title( "Auto compile" ), Description( "Update the preview after wiring changes. Turn off to compile on demand using Refresh. Values stay live." )]
	public bool Automatic { get; set; } = true;

	[Property, Description( "Freeze Time in all previews for this tab." )]
	public bool Paused
	{
		get;
		set { Seek( Seconds ); field = value; }
	}

	[Property, Range( 0, 4 ), Description( "Preview playback rate. The saved shader uses normal game time." )]
	public float Speed
	{
		get => speed;
		set { if ( float.IsFinite( value ) ) { Seek( Seconds ); speed = Math.Clamp( value, 0, 4 ); } }
	}

	[Property, Title( "Time (s)" ), Description( "Drag to scrub or enter a time in seconds. Scrubbing pauses playback." )]
	public float Seconds
	{
		get => Paused ? offset : offset + (float)Stopwatch.GetElapsedTime( stamp ).TotalSeconds * speed;
		set { if ( float.IsFinite( value ) ) { Paused = true; Seek( value ); } }
	}

	private void Seek( float seconds )
	{
		offset = seconds;
		stamp = Stopwatch.GetTimestamp();
	}
}

internal sealed partial class GraphPage
{
	private readonly Dictionary<string, string> thumbnails = new();
	private readonly List<SurfacePreview> visiblePreviews = new();

	internal bool ShowsPreview( GraphNode node ) => thumbnails.ContainsKey( node.Id );

	internal void TogglePreview( NodeView item )
	{
		var node = item.Model;
		if ( thumbnails.Remove( node.Id ) )
		{
			item.Panel?.ChildrenOfType<SurfacePreview.Viewport>().FirstOrDefault()?.Delete( true );
			return;
		}
		if ( document.Describe( node ) is not { Outputs.Length: > 0 } type ) return;
		thumbnails.Add( node.Id, type.Outputs[0] );
		if ( item.Panel != null ) AddThumbnail( item.Panel, node, type );
	}

	internal void AddThumbnail( NodePanel panel, GraphNode node, NodeDefinition type )
	{
		if ( type == null || !thumbnails.TryGetValue( node.Id, out var port ) ) return;
		if ( Array.IndexOf( type.Outputs, port ) < 0 )
		{
			if ( type.Outputs.Length == 0 )
			{
				thumbnails.Remove( node.Id );
				return;
			}
			thumbnails[node.Id] = port = type.Outputs[0];
		}

		// Node panels are virtualized. Unmounting releases the render target,
		// the preview scene and any in-flight compile for this socket.
		var tile = panel.AddChild<SurfacePreview.Viewport>();
		panel.SetChildIndex( tile, 1 );
		const float size = 112;
		tile.Style.Width = tile.Style.Height = size;
		tile.Style.AlignSelf = Align.Center;
		tile.Style.PointerEvents = PointerEvents.None;
		tile.Style.MarginTop = 2;
		tile.Style.MarginBottom = 4;
		// Keep the sockets accessible in tightly stacked rows. A preview is a view
		// preference, so opening it should never move nodes in the document.
		var bounds = panel.Item.Bounds;
		bool HasRoom( float top )
		{
			var area = new Rect( bounds.Left, top, bounds.Width, size + 8 );
			return !nodes.Values.Any( n => n != panel.Item && !n.IsBackdrop && n.Bounds.Overlaps( area ) );
		}
		if ( !HasRoom( bounds.Bottom ) && HasRoom( bounds.Top - size - 8 ) )
		{
			tile.AddClass( "node-preview" );
			tile.Style.Position = PositionMode.Absolute;
			tile.Style.Bottom = Length.Percent( 100 );
		}

		var sample = new SurfacePreview( tile, document, path, CaptureSnapshot(), false,
			(message, _) => tile.Tooltip = message, _ => { }, preview );
		visiblePreviews.Add( sample );
		tile.ReleaseThumbnail = () => { visiblePreviews.Remove( sample ); sample.Dispose(); };
		sample.Watch( node.Id, port );
		tile.ShowPreview( sample );
	}
}
