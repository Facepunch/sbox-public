using System.Buffers.Binary;
using System.Text;
using System.Threading.Tasks;
using SkiaSharp;
using System.IO;
using Topten.RichTextKit;

namespace Sandbox;

/// <summary>
/// Loads the font files under /fonts/ and picks the best face for a text style.
/// </summary>
internal class FontManager : FontMapper, ICharacterMatcher
{
	public static readonly FontManager Instance = new();

	/// <summary>
	/// One loaded font file. Menu fonts survive a game's Clear.
	/// </summary>
	record struct LoadedFont( SKTypeface Typeface, bool IsMenu );

	// Older addons still ask for the Material Icons families by name: each is drawn with the Material Symbols style it became
	static readonly Dictionary<string, string> LegacyIconFamilies = new( StringComparer.OrdinalIgnoreCase )
	{
		["Material Icons"] = "Material Symbols Outlined",
		["Material Icons Outlined"] = "Material Symbols Outlined",
		["Material Icons Round"] = "Material Symbols Rounded",
		["Material Icons Rounded"] = "Material Symbols Rounded",
		["Material Icons Sharp"] = "Material Symbols Sharp",
	};

	Dictionary<(string family, int weight, int width, SKFontStyleSlant slant), LoadedFont> _loadedFonts = new();
	Dictionary<(string family, int weight, bool italic), SKTypeface> _cache = new();
	List<FileWatch> _watchers = new();

	// Only used under the loaded-fonts lock.
	SKFont _fallbackFont;

	static FontManager()
	{
		// Do a custom glyph matcher for Linux/Mac to custom handle COLRv0 Emojis
		// They dont ship with vector emoji support on a system level, let's make it find
		// A font that does.
		if ( !OperatingSystem.IsWindows() )
			FontFallback.CharacterMatcher = Instance;
	}

	/// <summary>
	/// Every family name we have a face for.
	/// </summary>
	public IEnumerable<string> FontFamilies
	{
		get
		{
			lock ( _loadedFonts )
			{
				return _loadedFonts.SelectMany( x => new[] { x.Key.family, x.Value.Typeface.FamilyName } ).Distinct().ToList();
			}
		}
	}

	/// <summary>
	/// Load every .ttf and .otf under /fonts/ and keep watching the folder for new ones.
	/// </summary>
	public void LoadAll( BaseFileSystem fileSystem, bool isMenu )
	{
		lock ( _cache )
		{
			// new fonts can replace fallbacks and best-matches
			_cache.Clear();
		}

		var fontFiles = fileSystem.FindFile( "/fonts/", "*.ttf", true )
			.Union( fileSystem.FindFile( "/fonts/", "*.otf", true ) );

		Parallel.ForEach( fontFiles, font => Load( fileSystem, $"/fonts/{font}", isMenu ) );

		foreach ( var pattern in new[] { "*.ttf", "*.otf" } )
		{
			var watch = fileSystem.Watch( pattern );
			watch.OnChanges += w => OnFontFilesChanged( w, fileSystem, isMenu );
			_watchers.Add( watch );
		}
	}

	private void OnFontFilesChanged( FileWatch watch, BaseFileSystem fileSystem, bool isMenu )
	{
		lock ( _cache )
		{
			_cache.Clear();
		}

		foreach ( var file in watch.Changes )
		{
			try
			{
				Load( fileSystem, file, isMenu );
			}
			catch ( IOException e ) when ( e is FileNotFoundException or DirectoryNotFoundException )
			{
				// A deletion or unmount can leave a queued path with nothing to load.
				continue;
			}
		}
	}

	private void Load( BaseFileSystem fileSystem, string path, bool isMenu )
	{
		// Let Skia map physical fonts instead of copying their entire contents through a managed
		// stream. Packed and in-memory filesystems still use the stream path.
		var physicalPath = fileSystem.GetFullPath( path );
		var face = physicalPath is not null && File.Exists( physicalPath )
			? SKTypeface.FromFile( physicalPath )
			: SKTypeface.FromStream( fileSystem.OpenRead( path ) );
		if ( face is null ) return;

		var key = (FamilyName: GetFamilyName( face ), face.FontWeight, face.FontWidth, face.FontSlant);

		lock ( _loadedFonts )
		{
			// the first file in wins, later copies of the same face are dropped
			if ( !_loadedFonts.TryAdd( key, new LoadedFont( face, isMenu ) ) )
			{
				face.Dispose();
				return;
			}
		}

		Log.Trace( $"Loaded font {key.FamilyName} weight {key.FontWeight} width {key.FontWidth} (IsMenu: {isMenu})" );
	}

	/// <summary>
	/// The family name in the font file itself. Skia gets its name from the system, and DirectWrite moves words like "Condensed"
	/// out of the name into the width and weight: on Windows, Roboto Condensed is a narrow "Roboto". The file says the same everywhere.
	/// </summary>
	static string GetFamilyName( SKTypeface face )
	{
		const uint NameTable = 0x6E616D65; // 'name'
		const int Windows = 3, English = 0x409, Family = 1, TypographicFamily = 16;

		var name = face.FamilyName;
		if ( !face.TryGetTableData( NameTable, out var table ) || table.Length < 6 ) return name;

		int Read( int at ) => BinaryPrimitives.ReadUInt16BigEndian( table.AsSpan( at ) );
		int count = Read( 2 ), strings = Read( 4 ), best = 0;

		for ( int i = 0, at = 6; i < count && at + 12 <= table.Length; i++, at += 12 )
		{
			// The typographic family is there when the plain one has the weight or width in it, like "Roboto Light"
			int id = Read( at + 6 );
			if ( Read( at ) != Windows || Read( at + 4 ) != English || id is not (Family or TypographicFamily) || id < best ) continue;

			int length = Read( at + 8 ), start = strings + Read( at + 10 );
			if ( length == 0 || start + length > table.Length ) continue;

			best = id;
			name = Encoding.BigEndianUnicode.GetString( table, start, length );
		}

		return name;
	}

	/// <summary>
	/// The face to draw this style with. Falls back to a system font when we don't have the family.
	/// </summary>
	public override SKTypeface TypefaceFromStyle( IStyle style, bool ignoreFontVariants )
	{
		var key = (style.FontFamily, style.FontWeight, style.FontItalic);

		lock ( _cache )
		{
			if ( _cache.TryGetValue( key, out var cached ) ) return cached;
		}

		var face = GetBestTypeface( style );
		if ( face is null )
		{
			// The default mapper also returns a face for missing families, so check availability separately.
			if ( !string.IsNullOrEmpty( style.FontFamily ) )
			{
				using var systemFonts = SKFontManager.Default.GetFontStyles( style.FontFamily );
				if ( systemFonts.Count == 0 )
				{
					Log.Warning( $"FontManager: Font '{style.FontFamily}' not found" );
				}
			}

			face = Default.TypefaceFromStyle( style, ignoreFontVariants );
		}

		lock ( _cache )
		{
			_cache[key] = face;
		}

		return face;
	}

	/// <summary>
	/// The closest face we have in the style's family: matching slant if there is one, then the
	/// closest weight. Ties are settled by the faces themselves, never by the order they loaded in.
	/// </summary>
	private SKTypeface GetBestTypeface( IStyle style )
	{
		var family = style.FontFamily is { } asked && LegacyIconFamilies.TryGetValue( asked, out var symbols ) ? symbols : style.FontFamily;

		lock ( _loadedFonts )
		{
			SKTypeface best = null;
			(bool wrongSlant, int widthDistance, int weightDistance, int width, SKFontStyleSlant slant) bestRank = default;

			foreach ( var (key, font) in _loadedFonts )
			{
				if ( !string.Equals( key.family, family, StringComparison.OrdinalIgnoreCase )
					&& !string.Equals( font.Typeface.FamilyName, family, StringComparison.OrdinalIgnoreCase ) ) continue;

				// Prefer the requested slant, then normal width, then the closest weight. Width and slant break ties.
				bool italic = key.slant != SKFontStyleSlant.Upright;
				int widthDistance = Math.Abs( key.width - (int)SKFontStyleWidth.Normal );
				var rank = (italic != style.FontItalic, widthDistance, WeightDistance( key.weight, style.FontWeight ), key.width, key.slant);
				if ( best is not null && rank.CompareTo( bestRank ) >= 0 ) continue;

				bestRank = rank;
				best = font.Typeface;
			}

			return best;
		}
	}

	/// <summary>
	/// How far a face's weight is from the one asked for. Ties go the way CSS settles them:
	/// heavier for 400 and anything above 500, lighter for the rest.
	/// </summary>
	static int WeightDistance( int weight, int wanted )
	{
		bool preferHeavier = wanted == 400 || wanted > 500;
		bool preferredSide = (weight > wanted) == preferHeavier;
		return Math.Abs( weight - wanted ) * 2 + (preferredSide ? 0 : 1);
	}

	/// <summary>
	/// Drop every loaded font and stop watching for new ones. Menu fonts stay unless removeMenu is set.
	/// </summary>
	public void Clear( bool removeMenu )
	{
		foreach ( var watcher in _watchers )
		{
			watcher.Dispose();
		}
		_watchers.Clear();

		lock ( _loadedFonts )
		{
			_fallbackFont?.Dispose();
			_fallbackFont = null;

			foreach ( var (key, font) in _loadedFonts.ToArray() )
			{
				if ( !removeMenu && font.IsMenu )
					continue;

				_loadedFonts.Remove( key );
				font.Typeface.Dispose();
			}
		}

		lock ( _cache )
		{
			_cache.Clear();
		}
	}

	public SKTypeface MatchCharacter( string familyName, int weight, int width, SKFontStyleSlant slant, string[] bcp47, int character )
	{
		lock ( _loadedFonts )
		{
			var font = _fallbackFont ??= new SKFont();
			foreach ( var loaded in _loadedFonts.Values )
			{
				font.Typeface = loaded.Typeface;
				if ( font.ContainsGlyph( character ) )
					return loaded.Typeface;
			}
		}

		return SKFontManager.Default.MatchCharacter( familyName, weight, width, slant, bcp47, character );
	}
}
