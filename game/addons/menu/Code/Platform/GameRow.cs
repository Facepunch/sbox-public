using Sandbox;

namespace MenuProject.Platform;

/// <summary>
/// A row of games on a shelf - what it's called, where its games come from, and them once they've been fetched
/// </summary>
public sealed class GameRow( string title, string icon, Func<Task<Storage.QueryItem[]>> find )
{
	public string Title => title;
	public string Icon => icon;

	/// <summary>
	/// The games, as the Workshop has them - null until they've been fetched
	/// </summary>
	public Storage.QueryItem[] Games { get; private set; }

	public async Task RefreshAsync()
	{
		var games = await find();
		if ( games is null ) return;

		Games = games;
	}

	public void MoveToFront( ulong id )
	{
		if ( Games?.FirstOrDefault( x => x.Id == id ) is not { } game ) return;

		Games = Games.Where( x => x != game ).Prepend( game ).ToArray();
	}

	public void Remove( ulong id )
	{
		if ( Games is null ) return;

		Games = Games.Where( x => x.Id != id ).ToArray();
	}
}
