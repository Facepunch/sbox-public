using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sandbox.AssetCompiler.Textures;

using Vector4 = System.Numerics.Vector4;

/// <summary>Makes one texture: reads its pictures, puts its channels together, and encodes the result.</summary>
sealed class TextureBuilder( CompileContext context, TextureSettings settings, bool uncompressed )
{
	/// <summary>Limits nothing.</summary>
	const int AnySize = 1048576;

	/// <summary>The smaller side a texture's fallback copy is made from, and how large the copy is.</summary>
	const int FallbackSize = 32;

	/// <summary>Textures no larger than this are always stored as they are.</summary>
	const int LargestPlain = 32;

	/// <summary>One of the settings' pictures once it's read.</summary>
	sealed record Picture( TextureInput Settings, List<FloatImage[]> Frames, TextureOptions Options )
	{
		public FloatImage First => Frames[0][0];
	}

	/// <summary>The texture's frames, each with the mips of its faces.</summary>
	readonly List<List<FloatImage>[]> frames = [];

	readonly ColorSpace[] spaces = new ColorSpace[4];
	Channels written;
	Vector4 reflectivity = Vector4.Zero;
	readonly int[] reflections = new int[4];
	SpriteSheet sheet;
	int width, height, depth;
	int minSize, maxSize;
	bool noLod;

	void Use( string version )
	{
		var name = $"{TextureCompiler.VersionName} {version}";
		context.AddSpecial( name, TextureCompiler.VersionOf( name ) );
	}

	public void Run()
	{
		var fast = context.Argument<bool>( "fast" );
		var plain = context.Argument<bool>( "disableTextureRdo" );
		minSize = Math.Max( settings.MinSize, context.Argument<int>( "minmipsize" ) );
		maxSize = Math.Min( settings.MaxSize == 0 ? AnySize : settings.MaxSize, context.Argument( "maxmipsize", AnySize ) );

		var type = TextureSettings.ParseType( settings.Type );
		if ( type == TextureType.Unknown ) throw new CompileException( $"Textures can't be \"{settings.Type}\"" );
		if ( settings.Inputs.Count == 0 ) throw new CompileException( "The texture has no input textures" );
		if ( settings.Channels.Count == 0 ) throw new CompileException( "The texture has no output channels" );

		var pictures = settings.Inputs.ConvertAll( Read );
		if ( type == TextureType.Array ) pictures = pictures.ConvertAll( InLayers );
		var largest = context.Argument<int>( "maxcompiledtextureres" );

		var options = pictures.Aggregate( TextureOptions.None, ( all, x ) => all.With( x.Options ) );
		if ( options.MaxSize > 0 ) maxSize = Math.Min( maxSize, options.MaxSize );
		var format = ChooseFormat( options );
		if ( largest > 0 && type is (TextureType.Flat or TextureType.Cube) ) maxSize = Math.Min( maxSize, largest );
		if ( format.IsBlocks ) minSize = Math.Max( 4, minSize );
		maxSize = Math.Max( minSize, maxSize );

		foreach ( var channel in settings.Channels )
		{
			context.Token.ThrowIfCancellationRequested();
			Add( channel, pictures, type, format, options );
		}
		FillUnwritten();
		for ( var c = 0; c < 4; c++ ) reflectivity[c] /= Math.Max( 1, reflections[c] );

		if ( format == TextureFormat.Dxt5 && frames.SelectMany( x => x ).SelectMany( x => x ).All( IsOpaque ) ) format = TextureFormat.Dxt1;
		if ( format.IsUnstorable ) throw new CompileException( $"Textures can't be stored as {format.Name}" );
		if ( uncompressed ) format = format.Uncompressed;
		if ( fast ) context.Warning( "Compiled with the fast encoders, which lose quality" );

		Write( pictures, type, format, options, fast, plain );
	}

	// Reading

	Picture Read( TextureInput input )
	{
		var isCube = TextureSettings.ParseType( input.Type ) == TextureType.Cube;
		if ( TextureSettings.ParseType( input.Type ) == TextureType.Unknown ) throw new CompileException( $"Input texture {input.Name} has the unknown type \"{input.Type}\"" );
		if ( !ColorSpaces.IsKnown( input.ColorSpace ) && input.ColorSpace.Length > 0 ) context.Warning( $"Input texture {input.Name} has the unknown color space \"{input.ColorSpace}\"" );
		var space = ColorSpaces.Parse( input.ColorSpace );
		var file = input.File.Trim();
		if ( file.Length == 0 ) throw new CompileException( $"Input texture {input.Name} has no picture" );

		if ( file[0] == '[' )
		{
			var color = Image.FromColor( file, space );
			return Process( input, new( input, [isCube ? [.. Enumerable.Range( 0, 6 ).Select( _ => color.Clone() )] : [color]], TextureOptions.None ) );
		}
		if ( Path.IsPathFullyQualified( file ) ) throw new CompileException( $"{file} should be a path in the project" );

		FloatImage image;
		var options = TextureOptions.None;
		if ( context.Argument<FloatImage>( file ) is { } given )
		{
			image = given.Clone();
		}
		else if ( file.Equals( TextureSettings.SequencesFile, StringComparison.OrdinalIgnoreCase ) )
		{
			options = TextureOptions.Read( context, file );
			if ( settings.Sequences is not { } sequences ) throw new CompileException( "The texture has no sequences" );
			if ( sheet is not null ) throw new CompileException( "A texture can only have one sheet" );
			Use( SpriteSheet.VersionName );
			sheet = SpriteSheet.Build( context, sequences, space );
			image = sheet.Image.Clone();
		}
		else
		{
			options = TextureOptions.Read( context, file );
			image = Image.LoadFile( context, file, space );
		}

		if ( options.Brightness != 1 || options.BrightnessOffset != 0 ) ImageProcessors.Brighten( image, options.Brightness, options.BrightnessOffset, Use );
		if ( IsHeightForNormal( input, file ) ) image = ImageProcessors.HeightToNormal( image, Use );
		if ( input.SliceCount > 0 && input.SliceWidth > 0 && input.SliceHeight > 0 ) image = Image.CutSlices( image, input.SliceCount, input.SliceWidth, input.SliceHeight );

		var faces = !isCube ? [image] : CubeMaps.Cut( image )
			?? throw new CompileException( $"{file} is {image.Width}x{image.Height}, which isn't a cross, a strip of six squares or a panorama, so a cube can't be made from it" );
		return Process( input, new( input, [faces], options ) );
	}

	/// <summary>
	/// A picture whose slices are frames, as an array's are: each keeps to itself, and is as large as the others and there in
	/// every mip.
	/// </summary>
	static Picture InLayers( Picture picture ) => picture with
	{
		Frames = [.. picture.Frames.SelectMany( x => x ).SelectMany( face => Enumerable.Range( 0, face.Depth ).Select( z => new[] { face.Depth == 1 ? face : face.Slice( z ) } ) )],
	};

	/// <summary>Whether a picture that should be a normal map is named as a height map.</summary>
	static bool IsHeightForNormal( TextureInput input, string file ) =>
		input.Suffix.Equals( "normal", StringComparison.OrdinalIgnoreCase ) &&
		!file.Contains( $"_{input.Suffix}.", StringComparison.Ordinal ) && !file.Contains( $"_{input.Suffix}_", StringComparison.Ordinal ) &&
		(file.Contains( "_height.", StringComparison.Ordinal ) || file.Contains( "_height_", StringComparison.Ordinal ));

	Picture Process( TextureInput input, Picture picture )
	{
		foreach ( var frame in picture.Frames )
		{
			foreach ( var processor in input.Processors )
			{
				if ( picture.Options.InvertNormals ) foreach ( var face in frame ) ImageProcessors.InvertNormals( face, Use );
				var (oldWidth, oldHeight) = (frame[0].Width, frame[0].Height);
				var padded = false;
				for ( var f = 0; f < frame.Length; f++ ) (frame[f], padded) = ImageProcessors.Run( processor, frame[f], Use );
				if ( padded && ReferenceEquals( frame, picture.Frames[0] ) && (frame[0].Width > oldWidth || frame[0].Height > oldHeight) )
					(settings.DisplayWidth, settings.DisplayHeight) = (oldWidth, oldHeight);
			}
		}
		return picture;
	}

	TextureFormat ChooseFormat( TextureOptions options )
	{
		var name = options.Format.Length > 0 ? options.Format : settings.Format;
		var format = TextureFormats.Parse( name );
		if ( format == TextureFormat.Unknown ) throw new CompileException( $"Textures can't be stored as \"{name}\"" );
		if ( options.NoCompress ) format = format.Uncompressed;
		else if ( options.ForceBc7 ) format = format.Finest;
		return format;
	}

	// Putting channels together

	void Add( TextureOutputChannel channel, List<Picture> pictures, TextureType type, TextureFormat format, TextureOptions options )
	{
		var names = channel.Inputs.TakeWhile( x => x.Length > 0 ).ToList();
		if ( names.Count == 0 ) throw new CompileException( $"Output channels {channel.To} have no input texture" );
		var inputs = names.ConvertAll( name => pictures.Find( x => x.Settings.Name == name ) ?? throw new CompileException( $"Output channels {channel.To} come from {name}, which isn't an input texture" ) );
		if ( channel.From.Length == 0 || channel.From.Length != channel.To.Length ) throw new CompileException( $"Output channels \"{channel.To}\" can't come from \"{channel.From}\"" );
		var from = Indices( channel.From );
		var to = Indices( channel.To );

		// Several cubes are an array of them
		var sources = inputs.ConvertAll( x => x.Frames );
		if ( type == TextureType.Cube && inputs.Count > 1 )
		{
			if ( inputs.Any( x => x.Frames.Count != 1 || !x.First.SameSize( inputs[0].First ) ) ) throw new CompileException( "The cubes of an array need to be the same size" );
			sources = [[.. inputs.Select( x => x.Frames[0] )]];
		}

		var isFirst = frames.Count == 0;
		if ( !isFirst && sources[0].Count != frames.Count ) throw new CompileException( $"Output channels {channel.To} have {sources[0].Count} frames, and the ones before them {frames.Count}" );
		if ( sources.Any( x => x.Count != sources[0].Count ) ) throw new CompileException( $"The input textures of {channel.To} have different numbers of frames" );
		if ( !ColorSpaces.IsKnown( channel.ColorSpace ) && channel.ColorSpace.Length > 0 ) context.Warning( $"Output channels {channel.To} have the unknown color space \"{channel.ColorSpace}\"" );
		var space = ColorSpaces.Parse( channel.ColorSpace );
		if ( space == ColorSpace.Srgb && format.IsDeep ) space = ColorSpace.Linear;

		for ( var f = 0; f < sources[0].Count; f++ )
		{
			var frame = f;
			var faces = MipProcessors.Run( channel.Mips, sources.ConvertAll( IReadOnlyList<FloatImage> ( x ) => x[frame] ), options, Use );
			var count = faces[0].Count;
			if ( faces.Any( x => x.Count != count || !x[0].SameSize( faces[0][0] ) ) ) throw new CompileException( $"The faces of {channel.To} have different sizes" );

			var average = Vector4.Zero;
			foreach ( var face in faces ) average += face[^1].Average() / faces.Length;

			if ( frames.Count <= frame ) Start( faces, options, format, isFirst && frame == 0 );
			else Grow( faces, frame, options );

			ToSpace( faces, sources.SelectMany( x => x[frame] ), space );
			Merge( faces, frames[frame], from, to, options );
			for ( var c = 0; c < from.Length; c++ )
			{
				reflectivity[to[c]] += average[from[c]];
				reflections[to[c]]++;
				spaces[to[c]] = space;
				written |= (Channels)(1 << to[c]);
			}
		}
	}

	static int[] Indices( string letters ) => [.. letters.Select( x => "rgba".IndexOf( x ) is >= 0 and var index ? index : throw new CompileException( $"Channels are r, g, b and a, not \"{x}\"" ) )];

	/// <summary>Adds a frame with nothing in it yet. The first channels decide how large the texture is.</summary>
	void Start( List<FloatImage>[] faces, TextureOptions options, TextureFormat format, bool isFirst )
	{
		var top = faces[0][0];
		if ( isFirst )
		{
			if ( faces[0].Count > 1 && !top.IsPowerOfTwo && format.IsBlocks ) noLod = true;
			(width, height, depth) = Limit( top.Width, top.Height, top.Depth, Math.Max( 1, settings.Reduce ) );
		}
		frames.Add( [.. faces.Select( x => Chain( x, width, height, depth, x.Count > 1, options, copy: false ) )] );
	}

	(int Width, int Height, int Depth) Limit( int wide, int high, int deep, int reduce )
	{
		(wide, high, deep) = (Math.Max( 1, wide / reduce ), Math.Max( 1, high / reduce ), Math.Max( 1, deep / reduce ));
		var most = Math.Max( wide, Math.Max( high, deep ) );
		if ( most > maxSize )
		{
			var divide = most / maxSize;
			wide = Math.Max( 1, wide / divide );
			high = Math.Max( 1, high / divide );
			if ( deep > 1 ) deep = Math.Max( 1, deep / divide );
			wide = Math.Max( wide, minSize );
			high = Math.Max( high, minSize );
			if ( deep > 1 ) deep = Math.Max( deep, minSize );
			if ( settings.DisplayWidth > 0 && settings.DisplayHeight > 0 )
			{
				settings.DisplayWidth /= divide;
				settings.DisplayHeight /= divide;
			}
		}

		var least = deep > 1 ? Math.Min( Math.Min( wide, high ), deep ) : Math.Min( wide, high );
		if ( least < minSize )
		{
			// Rounded down, so that a side can still end up short of it
			var multiply = minSize / least;
			wide = Math.Min( wide * multiply, maxSize );
			high = Math.Min( high * multiply, maxSize );
			if ( deep > 1 ) deep = Math.Min( deep * multiply, maxSize );
		}
		return (wide, high, deep);
	}

	/// <summary>Makes the texture larger when channels after the first have more detail.</summary>
	void Grow( List<FloatImage>[] faces, int frame, TextureOptions options )
	{
		var current = frames[frame];
		if ( current.Length != faces.Length ) throw new CompileException( $"Output channels have {faces.Length} faces, and the ones before them {current.Length}" );
		var top = faces[0][0];
		var (wide, high, deep) = (top.Width, top.Height, top.Depth);
		if ( top.Largest > maxSize )
		{
			var divide = top.Largest / maxSize;
			(wide, high) = (Math.Max( 1, wide / divide ), Math.Max( 1, high / divide ));
			if ( deep > 1 ) deep = Math.Max( 1, deep / divide );
		}
		if ( wide <= width && high <= height && deep <= depth ) return;

		var most = Math.Max( width, Math.Max( height, depth ) );
		var mipped = current[0].Count > 1;
		mipped = most == 1 || most == minSize ? faces[0].Count > 1 : mipped || faces[0].Count > 1;
		(wide, high, deep) = (Math.Max( wide, width ), Math.Max( high, height ), Math.Max( deep, depth ));
		for ( var f = 0; f < current.Length; f++ ) current[f] = Chain( current[f], wide, high, deep, mipped, options, copy: true );
		if ( frame == frames.Count - 1 ) (width, height, depth) = (wide, high, deep);
	}

	/// <summary>Mips of a size, empty or with what <paramref name="source"/> has.</summary>
	List<FloatImage> Chain( List<FloatImage> source, int wide, int high, int deep, bool mipped, TextureOptions options, bool copy )
	{
		var mips = new List<FloatImage>();
		var isVolume = deep > 1;
		while ( true )
		{
			var mip = new FloatImage( wide, high, deep, Channels.None );
			mips.Add( mip );
			if ( copy )
			{
				var from = Fitting( source, mip, options );
				for ( var c = 0; c < 4; c++ ) if ( from.Has( c ) ) mip.SetChannel( c, from[c] );
			}
			if ( !mipped || wide == 1 && high == 1 && deep == 1 ) return mips;

			var (nextWide, nextHigh, nextDeep) = (wide / 2, high / 2, deep / 2);
			var least = isVolume ? Math.Min( Math.Min( nextWide, nextHigh ), nextDeep ) : Math.Min( nextWide, nextHigh );
			if ( least < minSize ) return mips;
			(wide, high, deep) = (Math.Max( 1, nextWide ), Math.Max( 1, nextHigh ), Math.Max( 1, nextDeep ));
		}
	}

	/// <summary>The smallest of some mips that has all the detail <paramref name="mip"/> can show, at its size.</summary>
	static FloatImage Fitting( List<FloatImage> source, FloatImage mip, TextureOptions options )
	{
		var best = source[0];
		foreach ( var candidate in source )
		{
			if ( candidate.Width < mip.Width || candidate.Height < mip.Height || candidate.Depth < mip.Depth ) break;
			best = candidate;
		}
		if ( best.Depth != mip.Depth ) throw new CompileException( $"Channels {best.Depth} deep can't go in a texture {mip.Depth} deep" );
		return best.Width == mip.Width && best.Height == mip.Height ? best : ImageFilters.Resize( best, mip.Width, mip.Height, options.ClampU || options.ClampV || options.ClampW );
	}

	/// <summary>Changes the mips' colors to how the texture stores them. Pictures other channels need as well are left alone.</summary>
	static void ToSpace( List<FloatImage>[] faces, IEnumerable<FloatImage> pictures, ColorSpace space )
	{
		if ( space is ColorSpace.Linear or ColorSpace.Unknown ) return;
		var shared = new HashSet<FloatImage>( pictures, ReferenceEqualityComparer.Instance );
		foreach ( var face in faces )
		{
			for ( var m = 0; m < face.Count; m++ )
			{
				if ( shared.Contains( face[m] ) ) face[m] = face[m].Clone();
				ColorSpaces.FromLinear( face[m], space );
			}
		}
	}

	void Merge( List<FloatImage>[] faces, List<FloatImage>[] output, int[] from, int[] to, TextureOptions options )
	{
		for ( var f = 0; f < faces.Length; f++ )
		{
			foreach ( var mip in output[f] )
			{
				var source = Fitting( faces[f], mip, options );
				for ( var c = 0; c < from.Length; c++ )
				{
					// Grey pictures only have red. Nothing says what see-through is without alpha
					var texels = source[from[c]];
					if ( texels is null && to[c] == 3 ) texels = Filled( mip.Texels, settings.ClearColor.W );
					mip.SetChannel( to[c], texels ?? source[0] ?? Filled( mip.Texels, source.Constant( 0 ) ) );
				}
			}
		}
	}

	static float[] Filled( int count, float value )
	{
		var values = new float[count];
		Array.Fill( values, value );
		return values;
	}

	void FillUnwritten()
	{
		for ( var c = 0; c < 4; c++ )
		{
			if ( ((int)written & (1 << c)) != 0 ) continue;
			reflectivity[c] = settings.ClearColor[c];
			foreach ( var mip in frames.SelectMany( x => x ).SelectMany( x => x ) ) mip.SetChannel( c, Filled( mip.Texels, settings.ClearColor[c] ) );
		}
	}

	static bool IsOpaque( FloatImage image ) => !image[3].AsSpan().ContainsAnyExcept( 1f );

	// Writing

	/// <summary>Whether the first three channels are a color, whose errors count by how much they show.</summary>
	bool IsSrgb => spaces[0] != ColorSpace.Linear && spaces[1] != ColorSpace.Linear && spaces[2] != ColorSpace.Linear;

	void Write( List<Picture> pictures, TextureType type, TextureFormat format, TextureOptions options, bool fast, bool plain )
	{
		var isCube = type == TextureType.Cube;
		var mipCount = options.NoMips ? 1 : frames[0][0].Count;
		var layers = type == TextureType.Array ? frames.Count : depth;
		var resource = new TextureResource
		{
			Reflectivity = reflectivity,
			Width = width,
			Height = height,
			Depth = layers,
			Format = format.Id,
			IsBlocks = format.IsBlocks,
			Compress = !uncompressed && Math.Max( width, Math.Max( height, layers ) ) > LargestPlain,
			DisplayWidth = settings.DisplayWidth,
			DisplayHeight = settings.DisplayHeight,
			MotionVectorDistance = settings.MotionVectorDistance,
			Sheet = sheet?.Write(),
		};
		PassThrough( pictures, type, format, resource );

		if ( settings.Clamp.X != 0 || options.ClampU ) resource.Flags |= TextureResource.Flag.ClampS;
		if ( settings.Clamp.Y != 0 || options.ClampV ) resource.Flags |= TextureResource.Flag.ClampT;
		if ( settings.Clamp.Z != 0 || options.ClampW ) resource.Flags |= TextureResource.Flag.ClampU;
		if ( settings.NoLod || options.NoLod || noLod ) resource.Flags |= TextureResource.Flag.NoLod;
		SetShape( type, resource );

		if ( settings.Hidden ) context.SetEditData( "HiddenAssetFlag", 1 );
		if ( sheet is not null )
		{
			context.SetEditData( "sheet", 1 );
			context.SetEditData( "sheet_sequences", sheet.Sequences );
			context.SetEditData( "sheet_animations", sheet.Animations );
		}

		if ( type == TextureType.Flat && frames.Count == 1 ) resource.Fallback = MakeFallback( fast, options.ClampU || options.ClampV || options.ClampW );
		if ( isCube )
		{
			if ( width != height || frames.Any( x => x.Length != 6 ) ) throw new CompileException( $"A cube needs six square faces, not {width}x{height}" );
			resource.Radiance = [.. frames.SelectMany( x => CubeMaps.Radiance( [.. x.Select( face => face[0] )] ) )];
		}
		if ( resource.File is null )
		{
			var rdo = resource.Compress && !fast && !plain && type != TextureType.Array ? RateDistortion.Choose( settings, format, frames, mipCount ) : null;
			for ( var mip = 0; mip < mipCount; mip++ )
			{
				context.Token.ThrowIfCancellationRequested();
				resource.Mips.Add( Encode( mip, format, fast, rdo ) );
			}
		}
		resource.Write( context, mipCount );
	}

	void SetShape( TextureType type, TextureResource resource )
	{
		if ( type == TextureType.Cube )
		{
			resource.Flags |= TextureResource.Flag.Cube;
			resource.Depth = frames.Count;
			if ( frames.Count > 1 || settings.Type.Equals( "CUBEARRAY", StringComparison.OrdinalIgnoreCase ) ) resource.Flags |= TextureResource.Flag.Array;
			if ( depth != 1 ) throw new CompileException( "The faces of a cube can't be volumes" );
		}
		else if ( type == TextureType.Volume )
		{
			if ( frames.Count > 1 ) throw new CompileException( "There are no arrays of volumes" );
			resource.Flags |= TextureResource.Flag.Volume;
		}
		else if ( type == TextureType.Array )
		{
			resource.Flags |= TextureResource.Flag.Array;
		}
		else if ( type == TextureType.Line && width != 1 && height != 1 )
		{
			// The engine loads it as a flat one that's a texel high or wide
			throw new CompileException( $"A texture of one dimension can't be {width}x{height}" );
		}
		else if ( frames.Count > 1 )
		{
			resource.Flags |= TextureResource.Flag.Array;
			resource.Depth = frames.Count;
		}
		else if ( depth != 1 )
		{
			throw new CompileException( $"A flat texture can't be {depth} deep" );
		}
	}

	/// <summary>All the frames and faces of a mip, one after another.</summary>
	(byte[] Plain, byte[] Compressible) Encode( int mip, TextureFormat format, bool fast, RateDistortion rdo )
	{
		var images = frames.SelectMany( x => x ).Select( x => x[mip] ).ToList();
		var size = format.Bytes( images[0].Width, images[0].Height, images[0].Depth );
		var plain = new byte[checked(size * images.Count)];
		var compressible = rdo is null || size <= TextureResource.LeastSaving || images[0].Depth > 1 ? null : new byte[plain.Length];
		for ( var i = 0; i < images.Count; i++ )
		{
			var encoded = TextureEncoder.Encode( images[i], format, IsSrgb, fast, compact: compressible is not null );
			encoded.CopyTo( plain, i * size );
			if ( compressible is null ) continue;
			rdo.Apply( encoded, images[i], IsSrgb );
			encoded.CopyTo( compressible, i * size );
		}
		return (plain, compressible);
	}

	byte[] MakeFallback( bool fast, bool clamp )
	{
		var mips = frames[0][0];
		var small = mips.FindIndex( x => Math.Min( x.Width, x.Height ) < FallbackSize );
		var source = small < 0 ? mips[^1] : mips[Math.Max( 0, small - 1 )];
		return TextureEncoder.Encode( ImageFilters.Resize( source, FallbackSize, FallbackSize, clamp ), uncompressed ? TextureFormat.Rgba8888 : TextureFormat.Dxt5, IsSrgb, fast );
	}

	/// <summary>Stores a picture's own file, when the settings ask for it and nothing changes what's in it.</summary>
	void PassThrough( List<Picture> pictures, TextureType type, TextureFormat format, TextureResource resource )
	{
		if ( !settings.Inputs.Any( x => x.PassThrough ) ) return;
		if ( settings.Inputs.Count != 1 ) throw new CompileException( "Only a texture made from one picture can hold its file" );
		var input = settings.Inputs[0];
		if ( input.File.StartsWith( '[' ) ) throw new CompileException( "A color has no file for the texture to hold" );
		if ( type != TextureType.Flat ) throw new CompileException( "Only a flat texture can hold a picture's file" );
		if ( settings.Channels.Count != 1 || settings.Channels[0].Mips.Algorithm is not ("" or "None") ) throw new CompileException( "A texture that holds a picture's file can't have mips" );

		foreach ( var processor in input.Processors )
		{
			resource.Flags |= processor.Algorithm.ToLowerInvariant() switch
			{
				"" or "none" => 0,
				"converttoycocg" => TextureResource.Flag.YCoCg,
				"dilatecolorintransparentpixels" => TextureResource.Flag.DilatedColor,
				_ => throw new CompileException( $"The engine can't do {processor.Algorithm} to a picture's file when it loads it" ),
			};
		}

		var isDxt5 = format == TextureFormat.Dxt5;
		resource.Format = Path.GetExtension( input.File ).ToLowerInvariant() switch
		{
			".jpg" => isDxt5 ? TextureFormats.JpegDxt5Id : TextureFormats.JpegId,
			".png" => isDxt5 ? TextureFormats.PngDxt5Id : TextureFormats.PngId,
			_ => throw new CompileException( $"The engine can only load .jpg and .png files from a texture, not {input.File}" ),
		};
		resource.File = context.ReadInput( input.File );
		resource.Compress = false;
	}
}
