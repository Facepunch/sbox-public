using Sandbox.Mounting;

/// <summary>
/// This component has a kill icon that can be used in the killfeed, or somewhere else.
/// </summary>
[Title( "#spawnmenu.tab.games" ), Order( 2050 ), Icon( "extension" )]
public class MountsPage : BaseSpawnMenu
{
	Dictionary<string, SpawnMenuOption> mountOptions = new ();

	protected override void OnVisibilityChanged()
	{
		base.OnVisibilityChanged();

		if ( IsVisible )
		{
			UpdateMounts();
		}
	}

	protected override void Rebuild()
	{
		mountOptions.Clear();
		var all = Sandbox.Mounting.Directory.GetAll().ToArray();
		var available = all.Where( x => x.Available ).ToArray();
		var unavailable = all.Where( x => !x.Available ).ToArray();

		if ( available.Any() )
		{
			AddHeader( "#spawnmenu.section.local" );

			foreach ( var entry in available.OrderBy( x => x.Title ) )
			{
				var ident = entry.Ident;
				var o = AddOption( "sports_esports", entry.Title, () => new MountContent() { Ident = ident, Mounted = () => ReloadFolders( ident ) } );
				o.Enabled = entry.Mounted;
				o.Key = ident;
				o.LoadChildren = () =>
				{
					_ = LoadFoldersAsync( ident, o );
					return [new SpawnMenuOption { Name = "…", Icon = "hourglass_top", Enabled = false }];
				};

				mountOptions[entry.Ident] = o;
			}
		}

		if ( unavailable.Any() )
		{
			AddHeader( "#spawnmenu.section.not_installed" );
			
			foreach ( var entry in unavailable.OrderBy( x => x.Title ) )
			{
				var o = AddOption( entry.Title, null );
				o.Enabled = false;

				mountOptions[entry.Ident] = o;
			}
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
			option.Enabled = true;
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

	private void UpdateMounts()
	{
		foreach ( var entry in Sandbox.Mounting.Directory.GetAll() )
		{
			if ( mountOptions.TryGetValue( entry.Ident, out var o ) )
			{
				o.Enabled = entry.Mounted;
			}
		}

		StateHasChanged();
	}
}
