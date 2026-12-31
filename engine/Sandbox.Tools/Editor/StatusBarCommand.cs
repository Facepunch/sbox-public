namespace Editor;

/// <summary>
/// Runs console commands from the status bar, without the console being open.
/// </summary>
internal sealed class StatusBarCommand : LineEdit
{
	public StatusBarCommand( Widget parent ) : base( parent )
	{
		PlaceholderText = "Enter Console Command";
		HorizontalSizeMode = SizeMode.Default;
		FixedWidth = 240;
		FixedHeight = Theme.ControlHeight;
		MaxHistoryItems = 20;
		HistoryCookie = "StatusBarCommand";

		SetAutoComplete( ConsoleWidget.BuildAutoCompleteOptions );
		ReturnPressed += Run;
	}

	void Run()
	{
		var command = Text.Trim();
		if ( command.Length == 0 ) return;

		Clear();
		AddHistory( command );

		if ( ConsoleWidget.Instance.IsValid() ) ConsoleWidget.Instance.RunCommand( command );
		else ConsoleSystem.Run( command );
	}
}
