using Sandbox.Engine;

namespace Sandbox.UI;

/// <summary>
/// A stylesheet loaded from mounted files or parsed from text, for use with <see cref="Panel.StyleSheet"/>.
/// </summary>
[Expose]
public class StyleSheet
{
	public static List<StyleSheet> Loaded
	{
		get
		{
			lock ( AllLoaded )
				return AllLoaded.Where( x => ReferenceEquals( x?.Context, UIContext.Game ) ).ToList();
		}
	}

	/// <summary>
	/// Every loaded sheet, in all contexts. Panels are built off the main thread too (tests run in parallel, UI built
	/// in tasks), so every access locks the list: an unlocked concurrent Add can leave a null slot, after which every
	/// lookup throws.
	/// </summary>
	internal static readonly List<StyleSheet> AllLoaded = new();

	static StyleSheet FindLoaded( string fileName, IUIContext context )
	{
		lock ( AllLoaded )
			return AllLoaded.FirstOrDefault( x => x != null && x.FileName == fileName && ReferenceEquals( x.Context, context ) );
	}

	/// <summary>
	/// Adds a freshly parsed sheet unless another thread loaded the same one meanwhile; returns the one to use.
	/// </summary>
	static StyleSheet AddLoaded( StyleSheet sheet )
	{
		lock ( AllLoaded )
		{
			var existing = AllLoaded.FirstOrDefault( x => x != null && x.FileName == sheet.FileName && ReferenceEquals( x.Context, sheet.Context ) );
			if ( existing != null )
				return existing;

			AllLoaded.Add( sheet );
			return sheet;
		}
	}

	/// <summary>
	/// Between sessions we clear the stylesheets, so one gamemode can't accidentally
	/// use cached values from another.
	/// </summary>
	internal static void ResetStyleSheets()
	{
		// Only reset sheets belonging to the current context, so we don't stomp another context (eg the menu)
		var context = UIContext.Current;

		lock ( AllLoaded )
		{
			for ( int i = AllLoaded.Count - 1; i >= 0; i-- )
			{
				var sheet = AllLoaded[i];
				if ( sheet == null || !ReferenceEquals( sheet.Context, context ) )
					continue;

				sheet.Release();
				AllLoaded.RemoveAt( i );
			}
		}

		Panel.ForgetPackageInlineStyleSheets();
	}

	/// <summary>
	/// At shutdown: every context's sheets go, with the images their styles hold.
	/// </summary>
	internal static void ReleaseAll()
	{
		lock ( AllLoaded )
		{
			foreach ( var sheet in AllLoaded ) sheet?.Release();
			AllLoaded.Clear();
		}

		Panel.ForgetPackageInlineStyleSheets();
	}

	public List<StyleBlock> Nodes { get; set; } = new List<StyleBlock>();

	// Rules bucketed by their subject's most selective key (id, first class, or element tag) so a
	// panel only tests rules that can match it. Selectors without any of those (*, bare pseudo-classes)
	// go in _other. Built once when parsing finishes (main thread); only read during the threaded style build.
	Dictionary<string, List<StyleBlock>> _byId;
	Dictionary<string, List<StyleBlock>> _byClass;
	Dictionary<string, List<StyleBlock>> _byElement;
	List<StyleBlock> _other;

	public string FileName { get; internal set; }
	internal FileWatch Watcher { get; private set; }
	public List<string> IncludedFiles { get; set; } = new List<string>();
	public Dictionary<string, string> Variables;
	public Dictionary<string, KeyFrames> KeyFrames = new Dictionary<string, KeyFrames>( StringComparer.OrdinalIgnoreCase );
	public Dictionary<string, MixinDefinition> Mixins = new Dictionary<string, MixinDefinition>( StringComparer.OrdinalIgnoreCase );

	internal IUIContext Context { get; private set; }

	/// <summary>
	/// Releases the filesystem watcher so we won't get file changed events.
	/// </summary>
	public void Release()
	{
		Watcher?.Dispose();
		Watcher = null;
	}

	public static StyleSheet FromFile( string filename, IEnumerable<(string key, string value)> variables = null, bool failSilently = false )
	{
		filename = BaseFileSystem.NormalizeFilename( filename );
		var context = UIContext.Current;

		var alreadyLoaded = FindLoaded( filename, context );
		if ( alreadyLoaded != null )
			return alreadyLoaded;

		var sheet = new StyleSheet();
		sheet.Context = context;
		sheet.UpdateFromFile( filename, failSilently, context );

		sheet.AddVariables( variables );
		sheet.FileName = filename;
		sheet.AddWatcher( filename );

		var loaded = AddLoaded( sheet );
		if ( loaded != sheet )
			sheet.Release();

		return loaded;
	}

	internal void AddFilename( string filename )
	{
		IncludedFiles.Add( filename );
		Watcher?.AddFile( filename );
	}

	/// <summary>
	/// Applies an inline stylesheet to the Panel. The name identifies the sheet, so it
	/// should be unique - the styles are parsed once and shared between all instances.
	/// </summary>
	[AttributeUsage( AttributeTargets.Class, AllowMultiple = false, Inherited = false )]
	public sealed class InlineAttribute : System.Attribute
	{
		/// <summary>
		/// A unique name identifying this stylesheet.
		/// </summary>
		public string Name;

		/// <summary>
		/// The stylesheet content.
		/// </summary>
		public string Styles;

		public InlineAttribute( string name, string styles )
		{
			Name = name;
			Styles = styles;
		}
	}

	string InlineSource;

	/// <summary>
	/// Get a stylesheet parsed from an inline string. The parsed sheet is cached under
	/// <paramref name="key"/> and shared - it only reparses if the content changes (hotload).
	/// </summary>
	public static StyleSheet FromInline( string content, string key )
	{
		var context = UIContext.Current;

		var alreadyLoaded = FindLoaded( key, context );
		if ( alreadyLoaded != null )
		{
			if ( !ReferenceEquals( alreadyLoaded.InlineSource, content ) && alreadyLoaded.InlineSource != content )
			{
				alreadyLoaded.InlineSource = content;
				alreadyLoaded.UpdateFromString( content, key );
				context.UISystem?.DirtyAllStyles();
			}

			return alreadyLoaded;
		}

		var sheet = new StyleSheet();
		sheet.Context = context;
		sheet.InlineSource = content;
		sheet.UpdateFromString( content, key );
		sheet.FileName = key;

		return AddLoaded( sheet );
	}

	public static StyleSheet FromString( string styles, string filename = "none", IEnumerable<(string key, string value)> variables = null )
	{
		try
		{
			return StyleParser.ParseSheet( styles, filename, variables, recover: true );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error parsing stylesheet: {e.Message}\n{e.StackTrace}" );
			return new StyleSheet();
		}
	}

	internal bool UpdateFromFile( string name, bool failSilently = false, IUIContext ctx = null )
	{
		ctx ??= UIContext.Current;

		if ( ctx.FileMount is null )
		{
			return false;
		}

		if ( failSilently && !ctx.FileMount.FileExists( name ) )
		{
			Nodes = new();
			return true;
		}

		try
		{
			var text = ctx.FileMount.ReadAllText( name );
			if ( text is null ) throw new System.IO.FileNotFoundException( "File not found", name );

			using ( new TaskContextScope( ctx ) )
			{
				return UpdateFromString( text, name, failSilently );
			}
		}
		catch ( Exception e )
		{
			if ( !failSilently )
			{
				Log.Warning( e, $"Error opening stylesheet: {name} ({e.Message})" );
			}

			Nodes = new();
		}

		return false;
	}

	internal bool UpdateFromString( string text, string filename = "none", bool failSilently = false )
	{
		try
		{
			// Keep any variables that were injected from outside (eg inherited from a parent) so a
			// reparse doesn't lose them
			var injected = Variables?.Select( x => (x.Key, x.Value) ).ToArray();

			var sheet = FromString( text, filename, injected );

			Nodes = sheet.Nodes;
			Variables = sheet.Variables;
			KeyFrames = sheet.KeyFrames;
			Mixins = sheet.Mixins;
			_byId = sheet._byId;
			_byClass = sheet._byClass;
			_byElement = sheet._byElement;
			_other = sheet._other;

			// Don't overwrite the included files if the stylesheet
			// failed to load, because it won't be able to hotload
			if ( sheet.IncludedFiles.Any() )
			{
				IncludedFiles = sheet.IncludedFiles;
			}

			sheet.Release();

			return true;
		}
		catch ( Exception e )
		{
			if ( !failSilently )
			{
				Log.Warning( e, $"Error opening stylesheet: {filename} ({e.Message})" );
			}

			Nodes = new();
		}

		return false;
	}

	void AddWatcher( string name )
	{
		Watcher?.Dispose();
		Watcher = null;

		if ( UIContext.Current.FileMount is null )
			return;

		//
		// Store the current context to pass through to the watcher because
		// we might be in a different scope later, and won't be able to find the files
		//
		var context = Context ?? UIContext.Current;

		Watcher = context.FileMount.Watch();
		Watcher.OnChanges += x =>
		{
			UpdateFromFile( name, true, context );

			// Watch any files that got @import'd during this reparse so editing them hotloads too
			foreach ( var file in IncludedFiles )
				Watcher?.AddFile( file );

			context.UISystem.DirtyAllStyles();
		};

		foreach ( var file in IncludedFiles )
		{
			Watcher.AddFile( file );
		}
	}

	internal void SetVariable( string key, string value, bool isdefault = false )
	{
		Variables ??= new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );

		if ( isdefault && Variables.ContainsKey( key ) ) return;

		// If it's another variable, straight swap it
		value = ReplaceVariables( value );

		Variables[key] = value;
	}

	public string GetVariable( string name, string defaultValue = default )
	{
		if ( Variables == null ) return defaultValue;
		if ( Variables.TryGetValue( name, out var val ) ) return val;
		return defaultValue;
	}

	public string ReplaceVariables( string str )
	{
		if ( !str.Contains( '$' ) ) return str; // fast exit

		// Match whole $variable tokens only, so $col doesn't stomp $color and a literal $ (eg $5.00) is left alone
		return System.Text.RegularExpressions.Regex.Replace( str, @"\$[A-Za-z_][A-Za-z0-9_-]*", m =>
		{
			if ( Variables != null && Variables.TryGetValue( m.Value, out var value ) )
				return value;

			throw new Exception( $"Unknown variable '{m.Value}'" );
		} );
	}

	internal void AddVariables( IEnumerable<(string key, string value)> variables )
	{
		if ( variables == null ) return;

		foreach ( var var in variables )
		{
			SetVariable( var.key, var.value );
		}
	}

	public void AddKeyFrames( KeyFrames frames )
	{
		KeyFrames[frames.Name] = frames;
	}

	/// <summary>
	/// Register a mixin definition.
	/// </summary>
	public void SetMixin( MixinDefinition mixin )
	{
		Mixins[mixin.Name] = mixin;
	}

	/// <summary>
	/// Try to get a mixin by name.
	/// </summary>
	public bool TryGetMixin( string name, out MixinDefinition mixin )
	{
		return Mixins.TryGetValue( name, out mixin );
	}

	/// <summary>
	/// Get a mixin by name or null if not found.
	/// </summary>
	public MixinDefinition GetMixin( string name )
	{
		Mixins.TryGetValue( name, out var mixin );
		return mixin;
	}

	/// <summary>
	/// Build the selector index from Nodes. Call after Nodes is finalised (parse/hotload).
	/// </summary>
	internal void BuildIndex()
	{
		_byId = null;
		_byClass = new Dictionary<string, List<StyleBlock>>( StringComparer.OrdinalIgnoreCase );
		_byElement = null;
		_other = new List<StyleBlock>();

		foreach ( var block in Nodes )
		{
			if ( block.Selectors == null )
				continue;

			foreach ( var sel in block.Selectors )
			{
				// Bucket by the subject's most selective required key (id > class > element).
				// A panel must satisfy that key in TestBroadphase, so narrowing is exact; only
				// universal or bare pseudo-class rules fall into _other.
				if ( sel.Id != null )
				{
					AddToBucket( ref _byId, sel.Id, block, StringComparer.OrdinalIgnoreCase );
				}
				else if ( sel.Classes != null && sel.Classes.Length > 0 )
				{
					AddToBucket( ref _byClass, sel.Classes[0], block, StringComparer.OrdinalIgnoreCase );
				}
				else if ( sel.Element != null )
				{
					AddToBucket( ref _byElement, sel.Element, block, StringComparer.Ordinal );
				}
				else
				{
					if ( _other.Count == 0 || _other[^1] != block )
						_other.Add( block );
				}
			}
		}
	}

	static void AddToBucket( ref Dictionary<string, List<StyleBlock>> map, string key, StyleBlock block, StringComparer comparer )
	{
		map ??= new Dictionary<string, List<StyleBlock>>( comparer );

		if ( !map.TryGetValue( key, out var list ) )
			map[key] = list = new List<StyleBlock>();

		if ( list.Count == 0 || list[^1] != block )
			list.Add( block );
	}

	/// <summary>
	/// Add the rules that could match <paramref name="selectorTarget"/> to <paramref name="output"/>. The exact
	/// TestBroadphase still runs, so the result is the same as testing every rule - just cheaper.
	/// </summary>
	internal void GatherCandidates( Panel selectorTarget, IStyleTarget target, HashSet<StyleBlock> seen, List<StyleBlock> output )
	{
		if ( _byClass == null )
		{
			Take( Nodes, target, seen, output ); // not indexed - test everything
			return;
		}

		Take( _other, target, seen, output );

		if ( _byId != null && selectorTarget.Id is { } id && _byId.TryGetValue( id, out var idList ) )
			Take( idList, target, seen, output );

		if ( _byElement != null && selectorTarget.ElementName is { } element && _byElement.TryGetValue( element, out var elementList ) )
			Take( elementList, target, seen, output );

		var classes = selectorTarget._class;
		if ( classes == null || _byClass.Count == 0 )
			return;

		foreach ( var c in classes )
		{
			if ( _byClass.TryGetValue( c, out var list ) )
				Take( list, target, seen, output );
		}
	}

	static void Take( List<StyleBlock> blocks, IStyleTarget target, HashSet<StyleBlock> seen, List<StyleBlock> output )
	{
		foreach ( var block in blocks )
		{
			if ( seen.Add( block ) && block.TestBroadphase( target ) )
				output.Add( block );
		}
	}
}
