using Sandbox.Engine;
using System;
using System.IO;
using System.Threading;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Manages Workshop and local-disk addons for the active game in the editor, supporting
	/// live runtime mounting, unmounting, and hotloading without restarting the editor.
	/// </summary>
	public static partial class Addons
	{
		/// <summary>
		/// A subscribed Steam Workshop addon targeting the current game.
		/// </summary>
		public sealed record WorkshopAddonEntry(
			ulong Id,
			string Title,
			string Author,
			string Thumbnail,
			string WorkshopUrl,
			bool IsEnabled,
			bool IsMounted,
			bool IsOverriddenByLocal,
			bool IsCurrentProject );

		/// <summary>
		/// A local addon or map project on disk that can be mounted live into the editor.
		/// </summary>
		public sealed record LocalAddonEntry(
			string Key,
			string Title,
			string Type,
			string RootPath,
			string AssetsPath,
			ulong WorkshopId,
			bool IsEnabled,
			bool IsMounted,
			bool IsCustom );

		static readonly Dictionary<string, LocalAddonMount> _localMounts = new( StringComparer.OrdinalIgnoreCase );
		static readonly Dictionary<ulong, Storage.QueryItem> _cachedWorkshopItems = new();
		static readonly SemaphoreSlim _operationGate = new( 1, 1 );
		static bool _hooksRegistered;

		/// <summary>
		/// Registers engine startup/shutdown hooks so editor local addons auto-mount and
		/// suppress conflicting Workshop copies during <c>GameInstance.LoadAsync</c>.
		/// </summary>
		internal static void RegisterEngineHooks()
		{
			if ( _hooksRegistered ) return;
			_hooksRegistered = true;

			WorkshopAddons.GetEditorSuppressedIds = GetSuppressedWorkshopIds;
			WorkshopAddons.LoadEditorLocalAddonsAsync = LoadEnabledLocalAddonsAsync;
			WorkshopAddons.ClearEditorLocalAddons = ClearLocalMounts;
		}

		/// <summary>
		/// The game package ident currently hosting addons (e.g. <c>facepunch.sandbox</c>),
		/// or <c>null</c> if the active game does not support addons.
		/// </summary>
		public static string TargetGameIdent
		{
			get
			{
				var pkg = Sandbox.Application.GamePackage;
				if ( pkg is null || !string.Equals( pkg.TypeName, "game", StringComparison.OrdinalIgnoreCase ) || !pkg.Info.AllowsAddons )
					return null;

				return Sandbox.Application.GameIdent;
			}
		}

		/// <summary>
		/// True when the active game supports addons and can manage them at runtime.
		/// </summary>
		public static bool IsAvailable => !string.IsNullOrWhiteSpace( TargetGameIdent );

		/// <summary>
		/// Workshop ID of the currently open project, or 0 if unpublished.
		/// </summary>
		public static ulong CurrentProjectWorkshopId => Project.Current?.Config.GetMetaOrDefault( "WorkshopId", 0UL ) ?? 0UL;

		/// <summary>
		/// Number of currently mounted local-disk addons.
		/// </summary>
		public static int MountedLocalCount => _localMounts.Values.Count( x => x.IsMounted );

		/// <summary>
		/// Number of currently mounted Workshop addons.
		/// </summary>
		public static int MountedWorkshopCount => GameInstanceDll.Current?.WorkshopItems.GetMountedAddonIds().Length ?? 0;

		/// <summary>
		/// Queries all subscribed Steam Workshop addons for <see cref="TargetGameIdent"/>.
		/// </summary>
		public static async Task<WorkshopAddonEntry[]> GetSubscribedWorkshopAddonsAsync( CancellationToken ct = default )
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) ) return [];

			var items = await WorkshopAddons.GetSubscribedAddonsAsync( gameIdent, ct );
			var overriddenIds = GetEnabledLocalWorkshopIds( gameIdent );
			var currentProjectId = CurrentProjectWorkshopId;
			var workshopItems = GameInstanceDll.Current?.WorkshopItems;

			var result = new List<WorkshopAddonEntry>( items.Length );
			foreach ( var item in items )
			{
				_cachedWorkshopItems[item.Id] = item;

				var isCurrent = currentProjectId != 0 && item.Id == currentProjectId;
				var isOverridden = !isCurrent && overriddenIds.Contains( item.Id );
				var isEnabled = WorkshopAddons.IsAddonEnabled( gameIdent, item.Id );
				var isMounted = workshopItems?.IsMounted( item.Id ) ?? false;

				result.Add( new WorkshopAddonEntry(
					Id: item.Id,
					Title: string.IsNullOrWhiteSpace( item.Title ) ? $"Workshop #{item.Id}" : item.Title,
					Author: item.OwnerName ?? "Workshop creator",
					Thumbnail: item.Thumbnail,
					WorkshopUrl: item.WorkshopUrl,
					IsEnabled: isEnabled,
					IsMounted: isMounted,
					IsOverriddenByLocal: isOverridden,
					IsCurrentProject: isCurrent ) );
			}

			return result
				.OrderBy( x => x.IsCurrentProject )
				.ThenBy( x => x.IsOverriddenByLocal )
				.ThenByDescending( x => x.IsEnabled )
				.ThenBy( x => x.Title, StringComparer.OrdinalIgnoreCase )
				.ToArray();
		}

		/// <summary>
		/// Lists discovered local projects targeting <see cref="TargetGameIdent"/> plus any custom local addon folders.
		/// </summary>
		public static IReadOnlyList<LocalAddonEntry> GetLocalAddons()
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) ) return [];

			return GetLocalAddonsForGame( gameIdent );
		}

		/// <summary>
		/// Enables or disables a subscribed Workshop addon and immediately mounts or unmounts it live.
		/// </summary>
		public static async Task<bool> SetWorkshopAddonEnabledAsync( ulong id, bool enabled, CancellationToken ct = default )
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) || id == 0 ) return false;

			await _operationGate.WaitAsync( ct );
			try
			{
				WorkshopAddons.SetAddonEnabled( gameIdent, id, enabled );

				var workshopItems = GameInstanceDll.Current?.WorkshopItems;
				if ( workshopItems is null ) return false;

				using var scope = GlobalContext.GameScope();

				if ( enabled )
				{
					var currentId = CurrentProjectWorkshopId;
					var overridden = GetEnabledLocalWorkshopIds( gameIdent );
					if ( id == currentId || overridden.Contains( id ) )
					{
						NotifyChanged();
						return true;
					}

					if ( !_cachedWorkshopItems.TryGetValue( id, out var queryItem ) )
					{
						var fetched = await Storage.GetItemAsync( id, ct );
						if ( fetched is not null )
						{
							_cachedWorkshopItems[id] = fetched;
							queryItem = fetched;
						}
					}

					queryItem ??= new Storage.QueryItem { Id = id };
					var ok = await workshopItems.MountAddonAsync( queryItem, ct );
					NotifyChanged();
					return ok;
				}
				else
				{
					await workshopItems.UnmountAddonAsync( id, ct );
					NotifyChanged();
					return true;
				}
			}
			finally
			{
				_operationGate.Release();
			}
		}

		/// <summary>
		/// Enables or disables all subscribed Workshop addons (skipping the open project and local overrides).
		/// </summary>
		public static async Task SetAllWorkshopAddonsEnabledAsync( bool enabled, CancellationToken ct = default )
		{
			var entries = await GetSubscribedWorkshopAddonsAsync( ct );
			foreach ( var entry in entries )
			{
				if ( entry.IsCurrentProject || entry.IsOverriddenByLocal ) continue;
				if ( entry.IsEnabled == enabled && entry.IsMounted == enabled ) continue;

				await SetWorkshopAddonEnabledAsync( entry.Id, enabled, ct );
			}
		}

		/// <summary>
		/// Enables or disables a local disk addon and immediately mounts or unmounts it live.
		/// When enabling a local addon whose Workshop ID matches a mounted Workshop copy, the Workshop copy is unmounted first.
		/// </summary>
		public static async Task<bool> SetLocalAddonEnabledAsync( string key, bool enabled, CancellationToken ct = default )
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) || string.IsNullOrWhiteSpace( key ) ) return false;

			key = NormalizeKey( key );

			await _operationGate.WaitAsync( ct );
			try
			{
				var enabledSet = ReadEnabledLocalKeys( gameIdent );
				if ( enabled ) enabledSet.Add( key );
				else enabledSet.Remove( key );
				WriteEnabledLocalKeys( gameIdent, enabledSet );

				var entry = GetLocalAddonsForGame( gameIdent ).FirstOrDefault( x => string.Equals( x.Key, key, StringComparison.OrdinalIgnoreCase ) );
				using var scope = GlobalContext.GameScope();

				if ( enabled )
				{
					if ( entry is null )
					{
						NotifyChanged();
						return false;
					}

					// Automatically unmount the Workshop copy of the same addon so stale Workshop files don't collide.
					if ( entry.WorkshopId != 0 && GameInstanceDll.Current?.WorkshopItems.IsMounted( entry.WorkshopId ) == true )
					{
						await GameInstanceDll.Current.WorkshopItems.UnmountAddonAsync( entry.WorkshopId, ct );
					}

					var ok = await MountLocalEntryInternalAsync( entry, ct );
					NotifyChanged();
					return ok;
				}
				else
				{
					ulong fallbackWorkshopId = 0;
					if ( _localMounts.TryGetValue( key, out var mount ) )
					{
						fallbackWorkshopId = mount.WorkshopId;
						_localMounts.Remove( key );
						await mount.UnloadAsync( ct );
						mount.Dispose();
					}
					else if ( entry is not null )
					{
						fallbackWorkshopId = entry.WorkshopId;
					}

					// If the user still has the Workshop copy enabled and subscribed, seamlessly restore it.
					if ( fallbackWorkshopId != 0
						&& fallbackWorkshopId != CurrentProjectWorkshopId
						&& Storage.IsSubscribed( fallbackWorkshopId )
						&& WorkshopAddons.IsAddonEnabled( gameIdent, fallbackWorkshopId )
						&& !GetEnabledLocalWorkshopIds( gameIdent ).Contains( fallbackWorkshopId )
						&& GameInstanceDll.Current?.WorkshopItems is { } workshopItems )
					{
						var queryItem = _cachedWorkshopItems.GetValueOrDefault( fallbackWorkshopId )
							?? await Storage.GetItemAsync( fallbackWorkshopId, ct )
							?? new Storage.QueryItem { Id = fallbackWorkshopId };
						await workshopItems.MountAddonAsync( queryItem, ct );
					}

					NotifyChanged();
					return true;
				}
			}
			finally
			{
				_operationGate.Release();
			}
		}

		/// <summary>
		/// Re-scans and hotloads a single mounted local addon from disk.
		/// </summary>
		public static async Task ReloadLocalAddonAsync( string key, CancellationToken ct = default )
		{
			if ( string.IsNullOrWhiteSpace( key ) ) return;
			key = NormalizeKey( key );

			await _operationGate.WaitAsync( ct );
			try
			{
				if ( !_localMounts.TryGetValue( key, out var mount ) || !mount.IsMounted ) return;

				using var scope = GlobalContext.GameScope();
				await mount.ReloadAsync( ct );
				NotifyChanged();
			}
			finally
			{
				_operationGate.Release();
			}
		}

		/// <summary>
		/// Re-scans and hotloads all currently mounted local addons from disk.
		/// </summary>
		public static async Task ReloadAllLocalAddonsAsync( CancellationToken ct = default )
		{
			await _operationGate.WaitAsync( ct );
			try
			{
				if ( _localMounts.Count == 0 ) return;

				using var scope = GlobalContext.GameScope();
				foreach ( var mount in _localMounts.Values.ToArray() )
				{
					if ( mount.IsMounted )
					{
						await mount.ReloadAsync( ct );
					}
				}
				NotifyChanged();
			}
			finally
			{
				_operationGate.Release();
			}
		}

		/// <summary>
		/// Registers a custom local addon path (a <c>.sbproj</c> file, a project root directory, or an <c>Assets</c> directory)
		/// and optionally mounts it immediately.
		/// </summary>
		public static async Task<LocalAddonEntry> AddLocalAddonAsync( string path, bool enableImmediately = true, CancellationToken ct = default )
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) || string.IsNullOrWhiteSpace( path ) ) return null;

			var resolved = ResolveLocalPath( path );
			if ( resolved is null ) return null;

			var custom = ReadCustomLocalPaths( gameIdent );
			if ( !custom.Any( x => string.Equals( x, resolved.Value.Key, StringComparison.OrdinalIgnoreCase ) ) )
			{
				custom.Add( resolved.Value.Key );
				WriteCustomLocalPaths( gameIdent, custom );
			}

			if ( enableImmediately )
			{
				await SetLocalAddonEnabledAsync( resolved.Value.Key, true, ct );
			}
			else
			{
				NotifyChanged();
			}

			return GetLocalAddonsForGame( gameIdent ).FirstOrDefault( x => string.Equals( x.Key, resolved.Value.Key, StringComparison.OrdinalIgnoreCase ) );
		}

		/// <summary>
		/// Unmounts and removes a manually added custom local addon path.
		/// </summary>
		public static async Task RemoveLocalAddonAsync( string key, CancellationToken ct = default )
		{
			var gameIdent = TargetGameIdent;
			if ( string.IsNullOrWhiteSpace( gameIdent ) || string.IsNullOrWhiteSpace( key ) ) return;

			key = NormalizeKey( key );
			await SetLocalAddonEnabledAsync( key, false, ct );

			var custom = ReadCustomLocalPaths( gameIdent );
			if ( custom.RemoveAll( x => string.Equals( x, key, StringComparison.OrdinalIgnoreCase ) ) > 0 )
			{
				WriteCustomLocalPaths( gameIdent, custom );
				NotifyChanged();
			}
		}

		static IReadOnlySet<ulong> GetSuppressedWorkshopIds( string gameIdent )
		{
			var suppressed = GetEnabledLocalWorkshopIds( gameIdent );
			var currentId = CurrentProjectWorkshopId;
			if ( currentId != 0 )
			{
				suppressed.Add( currentId );
			}

			return suppressed;
		}

		static HashSet<ulong> GetEnabledLocalWorkshopIds( string gameIdent )
		{
			var ids = new HashSet<ulong>();
			foreach ( var entry in GetLocalAddonsForGame( gameIdent ) )
			{
				if ( entry.IsEnabled && entry.WorkshopId != 0 )
				{
					ids.Add( entry.WorkshopId );
				}
			}
			return ids;
		}

		static async Task LoadEnabledLocalAddonsAsync( string gameIdent, CancellationToken ct )
		{
			if ( string.IsNullOrWhiteSpace( gameIdent ) ) return;

			var entries = GetLocalAddonsForGame( gameIdent );
			foreach ( var entry in entries )
			{
				if ( !entry.IsEnabled ) continue;
				if ( ct.IsCancellationRequested ) break;

				try
				{
					await MountLocalEntryInternalAsync( entry, ct );
				}
				catch ( Exception e ) when ( e is not OperationCanceledException )
				{
					Log.Warning( e, $"Couldn't mount local addon '{entry.Title}' from {entry.AssetsPath}" );
				}
			}
		}

		static async Task<bool> MountLocalEntryInternalAsync( LocalAddonEntry entry, CancellationToken ct )
		{
			if ( _localMounts.TryGetValue( entry.Key, out var existing ) && existing.IsMounted )
				return true;

			var excludedRoot = Project.Current?.HasAssetsPath() == true ? Project.Current.GetAssetsPath() : null;
			var mount = new LocalAddonMount( entry.Key, entry.Title, entry.AssetsPath, entry.WorkshopId, excludedRoot );
			if ( await mount.LoadAsync( ct ) )
			{
				_localMounts[entry.Key] = mount;
				return true;
			}

			mount.Dispose();
			return false;
		}

		static void ClearLocalMounts()
		{
			foreach ( var mount in _localMounts.Values )
			{
				mount.Dispose();
			}
			_localMounts.Clear();
		}

		static List<LocalAddonEntry> GetLocalAddonsForGame( string gameIdent )
		{
			var enabledKeys = ReadEnabledLocalKeys( gameIdent );
			var customKeys = ReadCustomLocalPaths( gameIdent );
			var currentConfig = Project.Current is not null ? NormalizeKey( Project.Current.ConfigFilePath ) : null;
			var currentRoot = Project.Current is not null ? NormalizeKey( Project.Current.GetRootPath() ) : null;

			var entries = new Dictionary<string, LocalAddonEntry>( StringComparer.OrdinalIgnoreCase );

			// 1. Auto-discover known local projects from ProjectList matching TargetGameIdent
			var projectList = new ProjectList();
			foreach ( var project in projectList.GetAll() )
			{
				if ( project.Broken || project.Config is null ) continue;

				var configKey = NormalizeKey( project.ConfigFilePath );
				var rootKey = NormalizeKey( project.GetRootPath() );
				if ( string.Equals( configKey, currentConfig, StringComparison.OrdinalIgnoreCase )
					|| string.Equals( rootKey, currentRoot, StringComparison.OrdinalIgnoreCase ) )
					continue;

				if ( project.Config.Type is not ("addon" or "map") )
					continue;

				var parent = project.Config.GetMetaOrDefault<string>( "ParentPackage", null );
				if ( !MatchesGameIdent( parent, gameIdent ) )
					continue;

				var assetsPath = project.GetAssetsPath();
				if ( !Directory.Exists( assetsPath ) )
					continue;

				var workshopId = project.Config.GetMetaOrDefault( "WorkshopId", 0UL );
				entries[configKey] = new LocalAddonEntry(
					Key: configKey,
					Title: string.IsNullOrWhiteSpace( project.Config.Title ) ? project.Config.Ident : project.Config.Title,
					Type: project.Config.Type,
					RootPath: project.GetRootPath(),
					AssetsPath: assetsPath,
					WorkshopId: workshopId,
					IsEnabled: enabledKeys.Contains( configKey ),
					IsMounted: _localMounts.TryGetValue( configKey, out var m ) && m.IsMounted,
					IsCustom: false );
			}

			// 2. Merge manually added custom local addon folders / .sbproj paths
			foreach ( var customKey in customKeys )
			{
				if ( entries.ContainsKey( customKey ) ) continue;
				if ( string.Equals( customKey, currentConfig, StringComparison.OrdinalIgnoreCase )
					|| string.Equals( customKey, currentRoot, StringComparison.OrdinalIgnoreCase ) )
					continue;

				var resolved = ResolveLocalPath( customKey );
				if ( resolved is null ) continue;

				var info = resolved.Value;
				entries[info.Key] = new LocalAddonEntry(
					Key: info.Key,
					Title: info.Title,
					Type: info.Type,
					RootPath: info.RootPath,
					AssetsPath: info.AssetsPath,
					WorkshopId: info.WorkshopId,
					IsEnabled: enabledKeys.Contains( info.Key ),
					IsMounted: _localMounts.TryGetValue( info.Key, out var m ) && m.IsMounted,
					IsCustom: true );
			}

			return entries.Values
				.OrderByDescending( x => x.IsEnabled )
				.ThenBy( x => x.Type == "addon" ? 0 : 1 )
				.ThenBy( x => x.Title, StringComparer.OrdinalIgnoreCase )
				.ToList();
		}

		readonly record struct ResolvedLocalAddon( string Key, string Title, string Type, string RootPath, string AssetsPath, ulong WorkshopId );

		static ResolvedLocalAddon? ResolveLocalPath( string path )
		{
			try
			{
				var full = Path.GetFullPath( path );

				// Case 1: direct .sbproj file
				if ( File.Exists( full ) && full.EndsWith( ".sbproj", StringComparison.OrdinalIgnoreCase ) )
				{
					return ResolveFromSbproj( full );
				}

				if ( !Directory.Exists( full ) )
					return null;

				// Case 2: project root directory containing a .sbproj
				var sbproj = Directory.EnumerateFiles( full, "*.sbproj", SearchOption.TopDirectoryOnly ).FirstOrDefault();
				if ( sbproj is not null )
				{
					return ResolveFromSbproj( sbproj );
				}

				// Case 3: raw directory (either an Assets folder or folder containing Assets/)
				var assetsSub = Path.Combine( full, "Assets" );
				var assetsPath = Directory.Exists( assetsSub ) ? assetsSub : full;
				var title = Path.GetFileName( full.TrimEnd( Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ) );
				return new ResolvedLocalAddon( NormalizeKey( full ), title, "addon", full, assetsPath, 0 );
			}
			catch
			{
				return null;
			}
		}

		static ResolvedLocalAddon? ResolveFromSbproj( string sbprojPath )
		{
			var project = new Project( sbprojPath );
			project.LoadMinimal();
			if ( project.Broken || project.Config is null ) return null;

			var assetsPath = project.GetAssetsPath();
			if ( !Directory.Exists( assetsPath ) ) return null;

			var title = string.IsNullOrWhiteSpace( project.Config.Title ) ? project.Config.Ident : project.Config.Title;
			var type = string.IsNullOrWhiteSpace( project.Config.Type ) ? "addon" : project.Config.Type;
			var workshopId = project.Config.GetMetaOrDefault( "WorkshopId", 0UL );
			return new ResolvedLocalAddon( NormalizeKey( sbprojPath ), title, type, project.GetRootPath(), assetsPath, workshopId );
		}

		static bool MatchesGameIdent( string candidate, string gameIdent )
		{
			if ( string.IsNullOrWhiteSpace( candidate ) || string.IsNullOrWhiteSpace( gameIdent ) ) return false;

			return Package.TryParseIdentParts( candidate, out var a )
				&& Package.TryParseIdentParts( gameIdent, out var b )
				&& string.Equals( a.org, b.org, StringComparison.OrdinalIgnoreCase )
				&& string.Equals( a.package, b.package, StringComparison.OrdinalIgnoreCase );
		}

		static string NormalizeKey( string path )
		{
			if ( string.IsNullOrWhiteSpace( path ) ) return string.Empty;
			return Path.GetFullPath( path ).Replace( '\\', '/' ).TrimEnd( '/' );
		}

		static string EnabledLocalCookieKey( string gameIdent ) => $"editor.addons.local.enabled.{gameIdent.ToLowerInvariant()}";
		static string CustomLocalCookieKey( string gameIdent ) => $"editor.addons.local.custom.{gameIdent.ToLowerInvariant()}";

		static HashSet<string> ReadEnabledLocalKeys( string gameIdent )
		{
			var list = EditorCookie?.Get<List<string>>( EnabledLocalCookieKey( gameIdent ), null );
			return list is null
				? new HashSet<string>( StringComparer.OrdinalIgnoreCase )
				: new HashSet<string>( list.Select( NormalizeKey ).Where( x => x.Length > 0 ), StringComparer.OrdinalIgnoreCase );
		}

		static void WriteEnabledLocalKeys( string gameIdent, HashSet<string> keys )
		{
			EditorCookie?.Set( EnabledLocalCookieKey( gameIdent ), keys.OrderBy( x => x, StringComparer.OrdinalIgnoreCase ).ToList() );
			EditorCookie?.Save();
		}

		static List<string> ReadCustomLocalPaths( string gameIdent )
		{
			var list = EditorCookie?.Get<List<string>>( CustomLocalCookieKey( gameIdent ), null );
			return list is null
				? new List<string>()
				: list.Select( NormalizeKey ).Where( x => x.Length > 0 ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
		}

		static void WriteCustomLocalPaths( string gameIdent, List<string> paths )
		{
			EditorCookie?.Set( CustomLocalCookieKey( gameIdent ), paths );
			EditorCookie?.Save();
		}

		static void NotifyChanged()
		{
			EditorEvent.Run( "addons.changed" );
		}
	}
}
