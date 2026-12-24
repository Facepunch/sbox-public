using Sandbox.Mounting;

public partial class PropsPage
{
	readonly Dictionary<string, SpawnMenuOption> mountOptions = new();
	SpawnMenuOption mountHeader;

	static MountInfo[] GetActiveMounts() => Sandbox.Mounting.Directory.GetAll()
		.Where( x => x.Available && x.Mounted )
		.ToArray();

	protected override void OnVisibilityChanged()
	{
		base.OnVisibilityChanged();

		if ( !IsVisible ) return;

		var mounts = GetActiveMounts();
		if ( mounts.Length == mountOptions.Count && mounts.All( x => mountOptions.ContainsKey( x.Ident ) ) )
			return;

		if ( mountHeader is not null )
			RemoveOption( mountHeader );

		AddMountOptions( mounts );
		RefreshTree();

		if ( ActivePanel is MountContent content && !mountOptions.ContainsKey( content.Ident ) )
		{
			SelectOption( "#spawnmenu.props.all" );
		}
	}

	void AddMountOptions( MountInfo[] mounts )
	{
		mountOptions.Clear();
		mountHeader = null;

		if ( mounts.Length == 0 ) return;

		mountHeader = AddHeader( "#spawnmenu.tab.games" );

		foreach ( var entry in mounts.OrderBy( x => x.Title ) )
		{
			var ident = entry.Ident;
			var option = AddOption( "sports_esports", entry.Title, () => new MountContent { Ident = ident, Mounted = () => ReloadFolders( ident ) } );
			option.Key = ident;
			option.LoadChildren = () =>
			{
				_ = LoadFoldersAsync( ident, option );
				return [new SpawnMenuOption { Name = "…", Icon = "hourglass_top", Enabled = false }];
			};

			mountOptions[ident] = option;
		}
	}

	void ReloadFolders( string ident )
	{
		if ( mountOptions.TryGetValue( ident, out var option ) ) _ = LoadFoldersAsync( ident, option );
	}

	async Task LoadFoldersAsync( string ident, SpawnMenuOption option )
	{
		var mount = Sandbox.Mounting.Directory.Get( ident );
		SpawnMenuOption[] folders = [];
		var ready = false;
		try
		{
			// Let the tree publish its placeholder children before replacing them.
			await Task.Yield();
			ready = mount is not null && await mount.PrepareAsync();
			if ( ready ) folders = await GameTask.RunInThreadAsync( () => FolderOptions( ident, mount.RootFolder ).ToArray() );
		}
		catch ( OperationCanceledException ) { return; }
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't list folders in mount '{ident}'." );
			ready = false;
		}
		if ( !this.IsValid() || !mountOptions.TryGetValue( ident, out var current ) || current != option ) return;
		option.Children.Clear();
		if ( ready && mount.IsMounted )
		{
			foreach ( var child in folders )
			{
				child.Parent = option;
				option.Children.Add( child );
			}
		}
		else
		{
			option.Children.Add( new SpawnMenuOption { Name = Game.Language.GetPhrase( "spawnmenu.mount.failed", new() { { "game", mount?.Title ?? ident } } ), Icon = "error_outline", Enabled = false, Parent = option } );
		}
		RefreshTree();
	}

	/// <summary>
	/// The folders under this one that have models somewhere inside, each opening onto its own.
	/// </summary>
	IEnumerable<SpawnMenuOption> FolderOptions( string ident, ResourceFolder folder )
	{
		if ( folder is null ) yield break;

		foreach ( var child in folder.Folders.OrderBy( x => x.Name, StringComparer.OrdinalIgnoreCase ) )
		{
			if ( !child.ContainsType( ResourceType.Model ) ) continue;

			var captured = child;
			yield return new SpawnMenuOption
			{
				Icon = "folder",
				Name = child.Name,
				Key = $"{ident}:{child.Path}",
				Tokenize = false,
				PanelCreator = () => new MountContent() { Ident = ident, Folder = captured, Mounted = () => ReloadFolders( ident ) },
				LoadChildren = captured.Folders.Any( x => x.ContainsType( ResourceType.Model ) ) ? () => FolderOptions( ident, captured ) : null
			};
		}
	}
}
