using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal abstract class AnimationDialog : AnimationPanel
{
	protected readonly Panel Body;
	protected readonly UI.Toolbar Actions;
	private readonly UI.Label _error;

	protected AnimationDialog( string title, string icon, Vector2 size, Vector2 minimum )
		: base( title, icon, size, minimum )
	{
		Body = Add.Panel();
		Body.Style.BackgroundColor = GraphColors.Panel;
		Body.Style.FlexDirection = FlexDirection.Column;
		Body.Style.FlexGrow = 1;
		Body.Style.MinHeight = 0;
		Body.Style.RowGap = 8;
		Body.Style.Padding = 12;
		_error = Add.Label( "" );
		_error.Style.FontColor = GraphColors.Red;
		_error.Style.Margin = 8;
		HideError();
		Actions = AddChild<UI.Toolbar>();
		Actions.AddSpacer();
	}

	public void Show()
	{
		Host.MoveToCenter();
		Host.Focus();
	}

	protected void Close() => Host.RequestClose();
	protected void HideError() => _error.Style.Display = DisplayMode.None;

	protected void ShowError( string message )
	{
		_error.Text = message;
		_error.Style.Display = DisplayMode.Flex;
	}

	protected static UI.ControlSheet Sheet( Panel parent, SerializedObject obj, params string[] names )
	{
		var sheet = parent.AddChild( new UI.ControlSheet { Target = names.Select( name => obj.GetProperty( name ) ).ToList() } );
		sheet.Style.FlexGrow = 1;
		return sheet;
	}
}
