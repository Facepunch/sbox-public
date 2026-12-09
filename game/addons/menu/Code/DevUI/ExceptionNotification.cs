using Sandbox.UI.Construct;

namespace Sandbox.UI.Dev;

/// <summary>
/// The latest error in the top right - what it said, on one line - washed amber each time it happens again, gone
/// 10 seconds after the last
/// </summary>
public class ExceptionNotification : Panel
{
	Label message;
	RealTimeSince TimeSinceLastError;

	public ExceptionNotification()
	{
		Build();
		SetClass( "hidden", true );
		TimeSinceLastError = 100;
	}

	/// <summary>
	/// Its insides - made again on a hotload, which doesn't run the constructor again
	/// </summary>
	void Build()
	{
		var text = message?.Text ?? "Something went wrong! This is an exception notice!";

		DeleteChildren( true );
		Add.Icon( "error" );
		message = Add.Label( text, "message" );
	}

	public override void OnHotloaded()
	{
		base.OnHotloaded();
		Build();
	}

	public override void Tick()
	{
		base.Tick();

		SetClass( "hidden", TimeSinceLastError > 10 );
		SetClass( "fresh", TimeSinceLastError < 0.05f );
		SetClass( "rumble", TimeSinceLastError < 0.3f );
	}

	internal void OnException( LogEvent entry )
	{
		message.Text = entry.Message?.Split( '\n', System.StringSplitOptions.RemoveEmptyEntries ).FirstOrDefault()?.Trim() ?? "null";
		TimeSinceLastError = 0;
	}
}
