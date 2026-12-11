using System;
using System.Collections.Generic;

namespace Sandbox;

/// <summary>
/// The maps <c>map</c> can load - <c>maplist</c>, and completing both.
/// </summary>
internal static class MapList
{
	/// <summary>
	/// The most maps <c>maplist</c> lists one by one. Past this it lists their folders.
	/// </summary>
	const int Limit = 50;

	[ConCmd( "maplist", ConVarFlags.Protected, Help = "List the maps you can load with 'map', filtered by a substring or path. When there are too many, lists their folders to narrow it down." )]
	[ConCmdAttribute.AutoCompleteProvider<AutoComplete>]
	public static void ListMaps( string filter = null )
	{
		var maps = Find( filter ).ToArray();

		if ( maps.Length <= Limit )
		{
			foreach ( var group in maps.GroupBy( x => x.Source ) )
			{
				Log.Info( $"{group.Key}:" );
				foreach ( var map in group ) Log.Info( $"  {map}" );
			}

			Log.Info( $"{maps.Length} map(s)" );
			return;
		}

		// Too many to read - list the folders below what they share, going down while there's only one
		var prefix = filter is { Length: > 0 } && maps.All( x => x.Target.StartsWith( filter, StringComparison.OrdinalIgnoreCase ) ) ? filter : "";
		IGrouping<string, Entry>[] folders;
		while ( (folders = GroupByFolder( maps, prefix ).ToArray()) is [var only] && only.Key.Length > prefix.Length )
			prefix = only.Key;

		foreach ( var folder in folders )
		{
			// Workshop maps are listed in full - there aren't many, and they've no folders to narrow them down
			if ( folder.Key == folder.First().Target || folder.First().IsWorkshop )
				foreach ( var map in folder ) Log.Info( $"  {map}" );
			else
				Log.Info( $"  {folder.Key}  - {folder.First().Source}, {folder.Count()} map(s)" );
		}

		Log.Info( $"{maps.Length} map(s) - too many to list, maplist <folder> to see one" );
	}

	/// <summary>
	/// A map <c>map</c> can load. Its title is only read when it's shown - a mount's can mean reading the game's files.
	/// </summary>
	readonly record struct Entry( string Target, string Source, Func<string> GetTitle )
	{
		public string Title => GetTitle?.Invoke();
		public bool IsWorkshop => Storage.TryParseWorkshopUri( Target, out _ );
		public override string ToString() => string.IsNullOrEmpty( Title ) ? Target : $"{Target}  - {Title}";
	}

	static IEnumerable<Entry> Find( string filter )
	{
		// Published map projects load by their Workshop item, like the map picker's local maps
		var local = (Project.All ?? [])
			.Where( x => x.Config.Type == "map" && !x.Broken && x.Package.WorkshopId != 0 )
			.Select( x => new Entry( Storage.GetWorkshopUri( x.Package.WorkshopId ), "Local", () => x.Config.Title ) );

		var installed = (new Storage.Query { InstalledOnly = true, TagsRequired = { "map" } }.RunCached()?.Items ?? [])
			.Select( x => new Entry( Storage.GetWorkshopUri( x.Id ), "Workshop", () => x.Title ) );

		// A project that's also installed from the Workshop is listed once, as the project
		var workshop = local.Concat( installed ).DistinctBy( x => x.Target );

		var mounts = Mounting.Directory.GetAll()
			.Select( x => Mounting.Directory.Get( x.Ident ) )
			.Where( x => x is { IsMounted: true } && Indexed( x ) )
			.SelectMany( mount => mount.GetAll( Mounting.ResourceType.Scene )
				.Where( x => !x.Flags.HasFlag( Mounting.ResourceFlags.DeveloperOnly ) )
				.Select( x => new Entry( x.Path, mount.Title, x is Mounting.ITitleProvider title ? () => title.Title : null ) ) )
			.OrderBy( x => x.Target, StringComparer.OrdinalIgnoreCase );

		return workshop.Concat( mounts ).Where( x => string.IsNullOrEmpty( filter )
			|| x.Target.Contains( filter, StringComparison.OrdinalIgnoreCase )
			|| (x.IsWorkshop && (x.Title?.Contains( filter, StringComparison.OrdinalIgnoreCase ) ?? false)) );

		// Reading a mount's resources before it's indexed would index it here and now
		static bool Indexed( Mounting.BaseGameMount mount )
		{
			if ( !mount.IsIndexed ) _ = mount.PrepareAsync();
			return mount.IsIndexed;
		}
	}

	/// <summary>
	/// Groups maps by the folder one level below their first <paramref name="prefix"/>.Length characters:
	/// <c>workshop://</c> or <c>mount://hl2/</c> at the top, or the map itself when it isn't in one.
	/// </summary>
	static IEnumerable<IGrouping<string, Entry>> GroupByFolder( IEnumerable<Entry> maps, string prefix )
	{
		return maps.GroupBy( x => Folder( x.Target ), StringComparer.OrdinalIgnoreCase );

		string Folder( string target )
		{
			// The top folder is the scheme and its first part, or just the scheme when that's all there is
			var scheme = target.IndexOf( "://", StringComparison.Ordinal );
			var top = scheme < 0 ? 0 : scheme + 3;

			var slash = target.IndexOf( '/', Math.Max( prefix.Length, top ) );
			if ( slash >= 0 ) return target[..(slash + 1)];
			return prefix.Length < top ? target[..top] : target;
		}
	}

	/// <summary>
	/// Completes <c>map</c> and <c>maplist</c> with the folders below what's typed, to go down one at a time,
	/// then the maps in them, then maps with it anywhere in their path - so e1m1 finds the Doom map.
	/// </summary>
	internal class AutoComplete : ConCmdAttribute.IAutoCompleteProvider
	{
		public static IEnumerable<ConCmdAttribute.AutoCompleteResult> GetAutoComplete( string partial )
		{
			partial ??= "";
			var maps = Find( partial ).OrderBy( x => !x.Target.StartsWith( partial, StringComparison.OrdinalIgnoreCase ) ).ToArray();

			// Workshop maps are offered by themselves rather than their folder, like maplist lists them
			var folders = GroupByFolder( maps.Where( x => !x.IsWorkshop && x.Target.StartsWith( partial, StringComparison.OrdinalIgnoreCase ) ), partial )
				.Where( x => x.Key != x.First().Target )
				.Select( x => new ConCmdAttribute.AutoCompleteResult { Command = x.Key, Description = $"{x.First().Source}, {x.Count()} map(s)" } );

			// With nothing typed, just the Workshop maps - the rest are in the folders
			var entries = maps.Where( x => partial.Length > 0 || x.IsWorkshop )
				.Select( x => new ConCmdAttribute.AutoCompleteResult { Command = x.Target, Description = string.IsNullOrEmpty( x.Title ) ? x.Source : x.Title } );

			return folders.Concat( entries );
		}
	}
}
