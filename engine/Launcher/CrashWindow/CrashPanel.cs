using Sandbox.Crash;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Sandbox;

/// <summary>Everything in the crash window.</summary>
class CrashPanel : Panel
{
	readonly Editor.PanelWindow window;
	readonly Action<Task> onComment;
	CrashDetails details;

	readonly Label reason;
	readonly Panel facts;
	readonly Button stackTab, logTab;
	readonly Panel stack;
	readonly TextEntry report, log;
	readonly Button copy;
	readonly TextEntry comment;
	readonly Panel upload;
	readonly Label uploadText;
	readonly IconPanel uploadIcon;
	readonly Button open, restart, close;

	List<CrashFrame> shownFrames;
	bool stackShown;
	RealTimeSince sinceCopied = 100;

	public CrashPanel( Editor.PanelWindow window, CrashDetails details, Action<Task> onComment )
	{
		this.window = window;
		this.onComment = onComment;

		AddClass( "editor-window crash" );
		StyleSheet.Load( "/styles/editor.scss" );
		StyleSheet.Load( "/styles/crash.scss" );

		var header = Add.Panel( "crash-header window-drag" );
		header.Add.Panel( "glow" );
		header.Add.Panel( "badge" ).Add.Icon( "heart_broken" );

		var heading = header.Add.Panel( "heading-text" );
		heading.Add.Label( $"{details.Process} crashed", "title" );
		reason = heading.Add.Label( "", "reason window-nodrag" );
		reason.Selectable = true;

		var buttons = header.Add.Panel( "titlebar" );
		buttons.AddChild( new Button( null, "remove", "windowbutton window-nodrag", window.Minimize ) );
		buttons.AddChild( new Button( null, "close", "windowbutton close window-nodrag", window.RequestClose ) );

		facts = Add.Panel( "facts" );

		var tabs = Add.Panel( "tabs" );
		stackTab = tabs.AddChild( new Button( "Call stack", "layers", "crash-tab", () => ShowTab( log: false ) ) );
		logTab = tabs.AddChild( new Button( "Log", "receipt_long", "crash-tab", () => ShowTab( log: true ) ) );
		tabs.Add.Panel( "grow" );
		copy = tabs.AddChild( new Button( "Copy report", "content_copy", "flatbutton", Copy ) );

		var body = Add.Panel( "crash-body" );
		stack = body.Add.Panel( "stack" );
		report = body.AddChild( new TextEntry { Multiline = true, ReadOnly = true } );
		report.AddClass( "log" );
		log = body.AddChild( new TextEntry { Multiline = true, ReadOnly = true } );
		log.AddClass( "log" );

		comment = AddChild( new TextEntry { Multiline = true, MaxLength = CrashComment.MaxLength, Placeholder = "What were you doing when it crashed? (optional)" } );
		comment.AddClass( "comment" );

		var footer = Add.Panel( "footer" );
		upload = footer.Add.Panel( "upload" );
		uploadIcon = upload.Add.Icon( "" );
		uploadText = upload.Add.Label( "" );
		footer.Add.Panel( "grow" );
		open = footer.AddChild( new Button( "", "open_in_new", "flatbutton", OpenReport ) );
		close = footer.AddChild( new Button( "Close", null, "flatbutton", Close ) );
		restart = footer.AddChild( new Button( "Restart", "restart_alt", "primarybutton", Restart ) );

		Show( details );
	}

	void Show( CrashDetails next )
	{
		details = next;

		reason.Text = details.Reason;

		facts.DeleteChildren( true );
		foreach ( var fact in details.Facts )
		{
			var row = facts.Add.Panel( "fact" );
			row.Add.Label( fact.Name, "name" );
			row.Add.Label( fact.Value, "value" ).Selectable = true;
		}

		if ( !stackShown || !SameFrames( details.Frames ) ) ShowStack();
		if ( report.Text != (details.Report ?? "") ) report.Text = details.Report ?? "";
		stackTab.Text = details.Report is null ? "Call stack" : "Report";
		ShowTab( logTab.Active );

		logTab.Disabled = string.IsNullOrEmpty( details.Log );
		if ( log.Text != (details.Log ?? "") ) log.Text = details.Log ?? "";

		comment.SetClass( "hidden", details.EventId is null );
		restart.SetClass( "hidden", details.RestartPath is null );

		var canOpen = details.Upload == CrashUpload.Sent && details.ReportUrl is not null;
		var hasDump = !canOpen && details.DumpPath is not null;
		open.SetClass( "hidden", !canOpen && !hasDump );
		open.Text = canOpen ? "Open report" : "Show dump";
		open.Icon = canOpen ? "open_in_new" : "folder_open";

		(uploadIcon.Text, uploadText.Text) = details.Upload switch
		{
			CrashUpload.Sending => ("sync", "Sending the report"),
			CrashUpload.Sent => ("check_circle", "Report sent"),
			CrashUpload.Reported => ("cloud_upload", "Reported automatically"),
			CrashUpload.Failed => ("cloud_off", "The report couldn't be sent"),
			_ when hasDump => ("computer", "Kept on this computer"),
			_ => ("cloud_off", "Not sent")
		};
		upload.SetClass( "sending", details.Upload == CrashUpload.Sending );
		upload.SetClass( "sent", details.Upload == CrashUpload.Sent );
		upload.SetClass( "failed", details.Upload == CrashUpload.Failed );
	}

	bool SameFrames( List<CrashFrame> frames ) =>
		ReferenceEquals( frames, shownFrames ) || (frames is not null && shownFrames is not null && frames.Select( x => x.ToString() ).SequenceEqual( shownFrames.Select( x => x.ToString() ) ));

	void ShowStack()
	{
		stackShown = true;
		shownFrames = details.Frames;
		stack.DeleteChildren( true );

		if ( shownFrames is null )
		{
			var reading = stack.Add.Panel( "placeholder" );
			reading.Add.Panel( "scan" ).Add.Panel( "beam" );
			reading.Add.Label( "Reading the call stack" );
			return;
		}

		if ( shownFrames.Count == 0 )
		{
			stack.Add.Panel( "placeholder" ).Add.Label( "The call stack couldn't be read" );
			return;
		}

		for ( var i = 0; i < shownFrames.Count; i++ )
		{
			var frame = shownFrames[i];
			var row = stack.Add.Panel( "frame" );
			row.SetClass( "crashed", i == 0 );
			row.SetClass( "managed", frame.IsManaged );
			row.SetClass( "unknown", !frame.HasSymbol );
			row.Style.AnimationDelay = Math.Min( i, 24 ) * 0.018f;

			row.Add.Label( $"{i}", "index" );
			row.Add.Label( frame.Module, "module" );
			row.Add.Label( frame.Method, "method" ).Selectable = true;
			if ( frame.Source is null ) continue;

			// The folders are the build machine's as often as not. Copy has the whole path
			var source = row.Add.Label( Path.GetFileName( frame.Source ), "source" );
			source.Selectable = true;
			source.Tooltip = frame.Source;
		}
	}

	void ShowTab( bool log )
	{
		stackTab.Active = !log;
		logTab.Active = log;
		stack.SetClass( "hidden", log || details.Report is not null );
		report.SetClass( "hidden", log || details.Report is null );
		this.log.SetClass( "hidden", !log );
	}

	public override void Tick()
	{
		if ( Launcher.TakeUpdate() is { } update ) Show( update );

		var writes = !string.IsNullOrWhiteSpace( comment.Text ) && details.EventId is not null;
		close.Text = writes ? "Send and close" : "Close";
		restart.Text = writes ? "Send and restart" : "Restart";

		copy.Text = sinceCopied < 1.5f ? "Copied" : logTab.Active ? "Copy log" : "Copy report";
		copy.Icon = sinceCopied < 1.5f ? "check" : "content_copy";
	}

	void Copy()
	{
		Clipboard.SetText( logTab.Active ? details.Log ?? "" : AsText() );
		sinceCopied = 0;
	}

	/// <summary>The crash for pasting into an issue or a chat, so without the log: that can have more in it than they'd want to share.</summary>
	string AsText()
	{
		var text = new StringBuilder();
		text.AppendLine( $"{details.Process} crashed: {details.Reason}" );
		text.AppendLine();
		foreach ( var fact in details.Facts ) text.AppendLine( $"{fact.Name}: {fact.Value}" );
		if ( details.Upload == CrashUpload.Sent && details.ReportUrl is not null ) text.AppendLine( $"Report: {details.ReportUrl}" );
		text.AppendLine();
		if ( details.Report is not null ) text.AppendLine( details.Report );
		foreach ( var frame in details.Frames ?? [] ) text.AppendLine( frame.ToString() );

		return text.ToString();
	}

	void OpenReport()
	{
		if ( details.Upload == CrashUpload.Sent && details.ReportUrl is not null ) DesktopApplication.Open( details.ReportUrl );
		else if ( File.Exists( details.DumpPath ) ) Process.Start( "explorer.exe", $"/select,\"{details.DumpPath}\"" )?.Dispose();
	}

	/// <summary>The window's own close button doesn't come through here: what they'd written goes nowhere unless they pressed send.</summary>
	void Close()
	{
		SendComment();
		window.Dispose();
	}

	void Restart()
	{
		try
		{
			using var process = Process.Start( new ProcessStartInfo( details.RestartPath, details.RestartArguments ?? "" )
			{
				UseShellExecute = true,
				WorkingDirectory = Path.GetDirectoryName( details.RestartPath )
			} );
		}
		catch ( Exception e )
		{
			// Leave the window up, it still has the stack in it
			Log.Warning( e, $"Couldn't start {details.RestartPath}" );
			uploadText.Text = $"Couldn't restart: {e.Message}";
			return;
		}

		Close();
	}

	bool commentSent;

	void SendComment()
	{
		if ( commentSent || details.EventId is null || details.Dsn is null || string.IsNullOrWhiteSpace( comment.Text ) ) return;
		commentSent = true;
		onComment( CrashComment.SendAsync( details.Dsn, details.EventId, comment.Text.Trim() ) );
	}
}
