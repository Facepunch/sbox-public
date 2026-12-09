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
		LoadArt( games );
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

	/// <summary>
	/// The rows' art, by url - held, or textures only being held weakly, it'd be gone again before a shelf's opened
	/// </summary>
	static readonly Dictionary<string, Texture> Art = new();

	static void LoadArt( IEnumerable<Storage.QueryItem> games )
	{
		foreach ( var url in games.Select( x => x.Thumbnail ).Where( x => x is not null ) )
		{
			if ( !Art.ContainsKey( url ) )
				Art[url] = Texture.Load( url, false );
		}
	}
}
