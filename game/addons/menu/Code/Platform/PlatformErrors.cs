using Sandbox;

namespace MenuProject.Platform;

/// <summary>
/// Everything that's gone wrong - downloads that failed, addons whose scripts wouldn't load - kept in one list for the
/// dock's errors button (ErrorsPanel) rather than a card or a toast each.
/// </summary>
public static class PlatformErrors
{
	/// <param name="Key">One per thing that failed - failing again replaces it</param>
	/// <param name="Help">What it means, or what to do about it</param>
	/// <param name="Details">Its script errors - shown when its row's opened</param>
	/// <param name="WorkshopId">The addon it's from - not on its row, but with its details (a link to its page) and when copied</param>
	public record Entry( string Key, string Icon, string Title, string Message, string Help, string Thumb, List<Script.ScriptError> Details = null, ulong WorkshopId = 0 );

	static readonly List<Entry> entries = new();
	static IDisposable downloads;

	/// <summary>
	/// Newest last
	/// </summary>
	public static IReadOnlyList<Entry> All => entries;

	public static int Count => entries.Count;

	/// <summary>
	/// Goes up whenever the list changes
	/// </summary>
	public static int Version { get; private set; }

	internal static void Init()
	{
		Shutdown();
		downloads = MenuUtility.OnWorkshopDownloadEnded( OnDownloadEnded );
	}

	internal static void Shutdown()
	{
		downloads?.Dispose();
		downloads = null;
	}

	public static void Add( Entry entry )
	{
		entries.RemoveAll( x => x.Key == entry.Key );
		entries.Add( entry );
		Version++;
	}

	public static void Remove( string key )
	{
		if ( entries.RemoveAll( x => x.Key == key ) > 0 )
			Version++;
	}

	/// <summary>
	/// The game's let go of its addons - its script errors are nothing to do with the next one. Failed downloads
	/// stay: they're still not downloaded.
	/// </summary>
	[Event( "game.addonscleared" )]
	static void ClearScriptErrors()
	{
		Unseen = 0;

		if ( entries.RemoveAll( x => x.Details is not null ) > 0 )
			Version++;
	}

	public static void Clear()
	{
		Unseen = 0;
		if ( entries.Count == 0 ) return;

		entries.Clear();
		Version++;
	}

	/// <summary>
	/// A failed download's listed - one that then comes down fine isn't an error any more
	/// </summary>
	static void OnDownloadEnded( (ulong Id, string Title, string Thumb, string Error, string ErrorHelp) ended )
	{
		var key = $"download:{ended.Id}";

		if ( ended.Error is null )
		{
			Remove( key );
			return;
		}

		Add( new Entry( key, "cloud_off", ended.Title, ended.Error, ended.ErrorHelp, ended.Thumb ) );
	}

	/// <summary>
	/// The whole list as plain text, newest first as it's shown - each script error on a line of its own under its addon
	/// </summary>
	public static string AsText()
	{
		var text = new System.Text.StringBuilder();

		foreach ( var entry in entries.AsEnumerable().Reverse() )
		{
			text.Append( entry.Title );
			if ( entry.WorkshopId != 0 ) text.Append( $" (Workshop {entry.WorkshopId})" );
			text.Append( ": " ).Append( entry.Message );
			if ( !string.IsNullOrEmpty( entry.Help ) ) text.Append( " - " ).Append( entry.Help );
			text.AppendLine();

			foreach ( var error in entry.Details ?? [] )
			{
				text.Append( "  " ).Append( error ).AppendLine();

				if ( !string.IsNullOrWhiteSpace( error.SourceLine ) )
					text.Append( "    " ).AppendLine( error.SourceLine.Trim() );
			}
		}

		return text.ToString();
	}

	/// <summary>
	/// Addons with script errors that haven't been looked at. While there are, a toast says so (ErrorsNotice) and the
	/// pause menu opens on the list. Nothing once the list has been up or the toast has had its time.
	/// </summary>
	public static int Unseen { get; private set; }

	public static void MarkSeen() => Unseen = 0;

	/// <summary>
	/// A Workshop addon the game left out, for the errors in its scripts
	/// </summary>
	[Event( "game.addondisabled" )]
	static void OnAddonDisabled( Storage.QueryItem addon, List<Script.ScriptError> errors )
	{
		Unseen++;

		var message = errors.Count == 1 ? "Disabled · 1 script error" : $"Disabled · {errors.Count} script errors";
		Add( new Entry( $"script:{addon.Id}", "extension_off", addon.Title, message, null, null, errors, addon.Id ) );
	}
}
