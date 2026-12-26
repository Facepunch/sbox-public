using Editor.Graphs;
using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.IO;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	private UI.Button problems;

	// Measure the popup from completed results. Resizing a visible native window stretches its last frame.
	private async void ShowProblems()
	{
		if ( Current is not {} page || problems.Disabled ) return;
		problems.Disabled = true;
		var version = page.Document.History.Version;
		var issues = await GraphCheck.ValidateAsync( page.FilePath, projectOnly: false );
		if ( !IsValid || closing ) return;
		problems.Disabled = false;
		if ( Current != page || !page.IsOpen ) return;
		if ( version != page.Document.History.Version )
		{
			status.ShowMessage( "Graph changed. Check again to see current results." );
			return;
		}

		_ = new GraphProblems( problems, page, issues, issue =>
		{
			if ( issue.Asset != null ) _ = OpenDocument( issue.Asset, issue, true, ++selectionRequest );
			else page.FocusIssue( issue );
		} );
	}
}

/// <summary>Check on demand. The preview can also report a backend error or a disconnected socket.</summary>
[StyleSheet.Inline( "shadergraph-problems", """
	.graph-problems { padding: 8px; gap: 6px; }
	.graph-problems .filename { flex-shrink: 1; white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
	.graph-problems .message { padding: 10px 6px; gap: 6px; align-items: center; }
	.graph-problems .problem { width: 100%; align-items: center; gap: 8px; padding: 6px; border-radius: 4px; }
	.graph-problems .problem:hover { background-color: #ffffff0d; }
	.graph-problems .problem .icon { font-size: 18px; color: #ff827a; }
	.graph-problems .problem.warning .icon { color: #ffc65f; }
	.graph-problems .problem .button-right-column { flex-shrink: 1; min-width: 0; gap: 3px; }
	.graph-problems .problem .button-text, .graph-problems .problem .button-help {
		white-space: nowrap; text-overflow: ellipsis; overflow: hidden;
	}
	.graph-problems .problem .button-text { font-weight: 600; }
	.graph-problems .problem .button-help { color: #c5cbcd; font-size: 11px; white-space: normal; max-height: 34px; }
	""" )]
internal sealed class GraphProblems : UI.Popup
{
	private readonly GraphPage page;
	private readonly Action<GraphDiagnostic> navigate;
	private const int RowHeight = 68;

	internal GraphProblems( Panel anchor, GraphPage page, GraphDiagnostic[] issues, Action<GraphDiagnostic> navigate )
	{
		this.page = page;
		this.navigate = navigate;
		AnchorRect = anchor.Box.Rect;
		SetPositioning( anchor, PositionMode.AboveRight, 4 );
		RemoveClass( "popup-panel" );
		AddClass( "editor-window graph-problems" );
		Style.Width = 500;
		Style.Height = Length.Auto;
		Style.FlexDirection = FlexDirection.Column;
		CloseWhenParentIsHidden = true;
		ShowResults( issues );
	}

	internal static string IssueIcon( GraphDiagnostic issue ) => issue.Severity == "Warning" ? "warning" : "error";
	internal static Color Tint( GraphDiagnostic issue ) => issue.Severity == "Warning" ? Color.FromBytes( 255, 198, 95 ) : Color.FromBytes( 255, 130, 122 );

	private void ShowResults( GraphDiagnostic[] issues )
	{
		if ( page.Diagnostic is {} preview && !issues.Contains( preview ) )
			issues = preview.Severity == "Warning" ? [.. issues, preview] : [preview, .. issues];
		var header = AddChild<UI.Toolbar>();
		header.Add.Label( Path.GetFileName( page.FilePath ), "filename" ).Tooltip = page.FilePath;
		header.AddSpacer();
		if ( issues.Length == 0 )
		{
			var message = Add.Panel( "message" );
			message.Add.Icon( "check_circle" ).Style.FontColor = Color.FromBytes( 132, 209, 152 );
			message.Add.Label( "No graph errors or warnings." );
			return;
		}

		var errors = issues.Count( i => i.Severity == "Error" );
		var warnings = issues.Length - errors;
		header.Add.Label( $"{errors} {(errors == 1 ? "error" : "errors")}, {warnings} {(warnings == 1 ? "warning" : "warnings")}" );
		header.AddButton( "", "content_copy", () => UI.Clipboard.SetText( string.Join( "\n", issues.Select( i => $"{Location( i )} - {i.Message}" ) ) ) )
			.Tooltip = "Copy all messages, including compiler details.";

		AddChild( new PopupRows<GraphDiagnostic>( issues, 5, RowHeight, "problem", Bind, Choose ) );

		void Bind( UI.Button button, GraphDiagnostic issue )
		{
			button.Text = Location( issue );
			button.Icon = IssueIcon( issue );
			button.Help = issue.Summary ?? issue.Message;
			var action = issue.Node == null && issue.Asset == null ? "Click to copy this message." : "Click to show this location.";
			button.Tooltip = $"{issue.Message}\n{action}";
			button.SetClass( "warning", issue.Severity == "Warning" );
		}
	}

	private string Location( GraphDiagnostic issue )
	{
		var title = issue.Severity;
		if ( issue.Asset != null ) title += " / " + Path.GetFileName( issue.Asset );
		else if ( issue.Node != null && page.Document.FindNodeOrDefault( issue.Node ) is {} node )
			title += " / " + NodeView.Describe( node, page.Document.Describe( node ), page.Document ).Name;
		if ( issue.Socket != null ) title += " / " + issue.Socket;
		return title;
	}

	private void Choose( GraphDiagnostic issue )
	{
		if ( issue.Node == null && issue.Asset == null ) UI.Clipboard.SetText( issue.Message );
		else if ( page.IsOpen ) navigate( issue );
		Delete();
	}
}
