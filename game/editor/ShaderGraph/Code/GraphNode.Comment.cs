using Sandbox;
using System;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

public enum CommentColor { White, Red, Green, Blue, Yellow, Purple, Orange }

internal readonly record struct CommentState( string Title, string Description, CommentColor Color, int Layer, Vector2 Size );

internal sealed partial class GraphNode
{
	// Allocate annotation storage only for comments. Keep the imported fields intact for exact undo.
	private sealed class Annotation( CommentState initial )
	{
		public readonly CommentState Original = initial;
		public CommentState Current = initial;
	}

	private Annotation annotation;
	private Annotation Note => annotation ??= new( ReadComment() );

	internal CommentState Comment
	{
		get => Note.Current;
		set
		{
			Note.Current = value;
			InvalidateAsset();
		}
	}

	internal static readonly Rect CommentLimits = Rect.FromPoints( new Vector2( 64 ), new Vector2( 10000 ) );

	private CommentState ReadComment()
	{
		if ( Kind != "CommentNode" ) throw new ArgumentException( "Choose a comment node." );
		var layer = data["Layer"] is JsonValue field && field.TryGetValue<int>( out var value ) ? value : 5;
		if ( !Enum.TryParse<CommentColor>( data["Color"]?.ToString(), true, out var color ) || !Enum.IsDefined( color ) )
			color = CommentColor.Green;
		return new( FunctionFields.Text( data["Title"] ) ?? "Untitled", FunctionFields.Text( data["Description"] ) ?? "",
			color, layer, GraphLayout.SizeOf( data ) );
	}

	private bool CommentChanged => annotation != null && annotation.Current != annotation.Original;

	private void WriteComment( JsonObject asset )
	{
		var (title, description, color, layer, size) = annotation.Current;
		var original = annotation.Original;
		if ( title != original.Title ) asset["Title"] = title;
		if ( description != original.Description ) asset["Description"] = description;
		if ( color != original.Color ) asset["Color"] = color.ToString();
		if ( layer != original.Layer ) asset["Layer"] = layer;
		if ( size != original.Size ) asset["Size"] = GraphLayout.Encode( size );
	}

	internal string RerouteComment => ReadText( "Comment" ) ?? "";

	internal void SetRerouteComment( GraphDocument document, string comment )
	{
		if ( Kind != "Reroute" ) throw new ArgumentException( "Choose a reroute node." );
		SetText( document, "Comment", comment );
	}
}
