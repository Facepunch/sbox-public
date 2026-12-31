using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Editor;

/// <summary>
/// Where every dock is, as it's saved. It's the XML layouts have always been saved as, so they can still be loaded.
/// </summary>
internal sealed class DockLayoutState
{
	const string RootName = "QtAdvancedDockingSystem";
	const int FileVersion = 1;
	const int UserVersion = 1;

	/// <summary>
	/// Splitters can't sensibly go deeper than this, and reading goes down with them.
	/// </summary>
	const int MaxDepth = 64;

	public string Central;
	public readonly List<Container> Containers = new();

	/// <summary>
	/// The main window's docks, or those in a window of their own.
	/// </summary>
	public sealed class Container
	{
		public bool Floating;

		/// <summary>Where the window's contents are, without its title bar. Null if it's not known.</summary>
		public LayoutRect? Geometry;
		public bool Maximized;

		public Splitter Root;
		public readonly List<SideBar> SideBars = new();
	}

	public abstract class Node;

	public sealed class Splitter : Node
	{
		public bool Horizontal;
		public readonly List<Node> Children = new();
		public int[] Sizes = [];
	}

	public sealed class Area : Node
	{
		public string Current;
		public readonly List<Dock> Docks = new();
	}

	public sealed class SideBar
	{
		/// <summary>An index into <see cref="DockSides.Pinned"/>.</summary>
		public int Side;
		public readonly List<Dock> Docks = new();
	}

	/// <summary>
	/// A dock that's somewhere in the layout. The size is how far it comes out, for one that's pinned.
	/// </summary>
	public readonly record struct Dock( string Name, bool Closed, int Size = 0 );

	/// <summary>
	/// Every dock in the layout.
	/// </summary>
	public IEnumerable<Dock> Docks
	{
		get
		{
			foreach ( var container in Containers )
			{
				foreach ( var dock in DocksIn( container.Root ) ) yield return dock;

				foreach ( var bar in container.SideBars )
				{
					foreach ( var dock in bar.Docks ) yield return dock;
				}
			}
		}
	}

	static IEnumerable<Dock> DocksIn( Node node ) => node switch
	{
		Area area => area.Docks,
		Splitter splitter => splitter.Children.SelectMany( DocksIn ),
		_ => []
	};

	//
	// Writing
	//

	/// <summary>
	/// The layout as it's saved: how long the text is, then the text, compressed.
	/// </summary>
	public byte[] ToBytes()
	{
		var root = new XElement( RootName,
			new XAttribute( "Version", FileVersion ),
			new XAttribute( "UserVersion", UserVersion ),
			new XAttribute( "Containers", Containers.Count ) );

		if ( Central is not null ) root.Add( new XAttribute( "CentralWidget", Central ) );
		foreach ( var container in Containers ) root.Add( Write( container ) );

		using var text = new MemoryStream();
		using ( var writer = XmlWriter.Create( text, new XmlWriterSettings { Encoding = new UTF8Encoding( false ) } ) )
			root.Save( writer );

		using var output = new MemoryStream();
		Span<byte> length = stackalloc byte[sizeof( int )];
		BinaryPrimitives.WriteInt32BigEndian( length, (int)text.Length );
		output.Write( length );

		using ( var zlib = new ZLibStream( output, CompressionLevel.Optimal, leaveOpen: true ) )
			zlib.Write( text.GetBuffer(), 0, (int)text.Length );

		return output.ToArray();
	}

	static XElement Write( Container container )
	{
		var element = new XElement( "Container", new XAttribute( "Floating", container.Floating ? 1 : 0 ) );
		if ( container.Floating ) element.Add( new XElement( "Geometry", DockGeometry.Write( container.Geometry ?? default, container.Maximized ) ) );

		element.Add( Write( container.Root ) );

		foreach ( var bar in container.SideBars )
		{
			element.Add( new XElement( "SideBar",
				new XAttribute( "Area", bar.Side ),
				new XAttribute( "Tabs", bar.Docks.Count ),
				bar.Docks.Select( x => new XElement( "Widget", new XAttribute( "Name", x.Name ), new XAttribute( "Closed", x.Closed ? 1 : 0 ), new XAttribute( "Size", x.Size ) ) ) ) );
		}

		return element;
	}

	static XElement Write( Node node )
	{
		if ( node is Area area )
		{
			return new XElement( "Area",
				new XAttribute( "Tabs", area.Docks.Count ),
				new XAttribute( "Current", area.Current ?? "" ),
				area.Docks.Select( x => new XElement( "Widget", new XAttribute( "Name", x.Name ), new XAttribute( "Closed", x.Closed ? 1 : 0 ) ) ) );
		}

		// The line is which way the handles go
		var splitter = (Splitter)node;
		return new XElement( "Splitter",
			new XAttribute( "Orientation", splitter.Horizontal ? "|" : "-" ),
			new XAttribute( "Count", splitter.Children.Count ),
			splitter.Children.Select( Write ),
			new XElement( "Sizes", string.Join( ' ', splitter.Sizes ) ) );
	}

	//
	// Reading
	//

	/// <summary>
	/// Read a saved layout. Null if there's anything wrong with it.
	/// </summary>
	public static DockLayoutState FromBytes( byte[] bytes )
	{
		try
		{
			using var stream = Decompress( bytes );
			return stream is null ? null : Read( XDocument.Load( stream ).Root );
		}
		catch ( Exception e ) when ( e is InvalidDataException or XmlException or FormatException or OverflowException )
		{
			return null;
		}
	}

	static Stream Decompress( byte[] bytes )
	{
		if ( bytes.AsSpan().StartsWith( "<?xml"u8 ) ) return new MemoryStream( bytes );
		if ( bytes.Length <= sizeof( int ) ) return null;

		return new ZLibStream( new MemoryStream( bytes, sizeof( int ), bytes.Length - sizeof( int ) ), CompressionMode.Decompress );
	}

	static DockLayoutState Read( XElement root )
	{
		if ( root.Name != RootName ) return null;

		var version = Number( root, "Version" );
		if ( version > FileVersion ) return null;
		if ( root.Attribute( "UserVersion" ) is not null && Number( root, "UserVersion" ) != UserVersion ) return null;

		var state = new DockLayoutState { Central = root.Attribute( "CentralWidget" )?.Value };
		foreach ( var element in root.Elements( "Container" ) ) state.Containers.Add( ReadContainer( element, version ) );

		return state.Containers.Count > 0 && !state.Containers[0].Floating ? state : null;
	}

	static Container ReadContainer( XElement element, int version )
	{
		var container = new Container { Floating = Number( element, "Floating" ) != 0 };

		if ( container.Floating )
		{
			var geometry = element.Element( "Geometry" ) ?? throw new FormatException( "A floating window without a geometry" );
			if ( DockGeometry.TryRead( geometry.Value, out var rect, out container.Maximized ) ) container.Geometry = rect;
		}

		if ( element.Element( "Splitter" ) is { } splitter ) container.Root = ReadSplitter( splitter, version, 0 );
		container.Root ??= new Splitter { Horizontal = true };

		foreach ( var bar in element.Elements( "SideBar" ) )
		{
			var side = Number( bar, "Area" );
			if ( side < 0 || side >= DockSides.Pinned.Length ) throw new FormatException( "A side bar on no side" );

			var sideBar = new SideBar { Side = side };
			sideBar.Docks.AddRange( bar.Elements( "Widget" ).Select( x => ReadDock( x ) with { Size = Number( x, "Size" ) } ) );
			container.SideBars.Add( sideBar );
		}

		return container;
	}

	static Splitter ReadSplitter( XElement element, int version, int depth )
	{
		if ( depth > MaxDepth ) throw new FormatException( "Too many splitters in each other" );

		var orientation = element.Attribute( "Orientation" )?.Value ?? "";
		if ( !orientation.StartsWith( '|' ) && !orientation.StartsWith( '-' ) ) throw new FormatException( "A splitter with no orientation" );

		// The first version had them the wrong way round
		var splitter = new Splitter { Horizontal = orientation.StartsWith( '|' ) != (version == 0) };

		foreach ( var child in element.Elements() )
		{
			if ( child.Name == "Splitter" ) splitter.Children.Add( ReadSplitter( child, version, depth + 1 ) );
			else if ( child.Name == "Area" ) splitter.Children.Add( ReadArea( child ) );
			else if ( child.Name == "Sizes" ) splitter.Sizes = ReadSizes( child.Value );
		}

		if ( splitter.Sizes.Length != Number( element, "Count" ) || splitter.Sizes.Length != splitter.Children.Count )
			throw new FormatException( "A splitter with the wrong number of sizes" );

		return splitter;
	}

	static int[] ReadSizes( string text ) => text.Split( (char[])null, StringSplitOptions.RemoveEmptyEntries )
		.Select( static x => Math.Max( int.Parse( x, CultureInfo.InvariantCulture ), 0 ) )
		.ToArray();

	static Area ReadArea( XElement element )
	{
		var area = new Area { Current = element.Attribute( "Current" )?.Value };
		area.Docks.AddRange( element.Elements( "Widget" ).Select( ReadDock ) );
		return area;
	}

	static Dock ReadDock( XElement element )
	{
		var name = element.Attribute( "Name" )?.Value;
		if ( string.IsNullOrEmpty( name ) ) throw new FormatException( "A dock without a name" );
		return new Dock( name, Number( element, "Closed" ) != 0 );
	}

	static int Number( XElement element, string name ) => int.Parse( element.Attribute( name )?.Value ?? "", CultureInfo.InvariantCulture );
}

/// <summary>
/// The bytes a floating window's place is saved as in a layout, written in hex.
/// </summary>
internal static class DockGeometry
{
	const uint Magic = 0x1D9D0CB;
	const ushort Version = 3;

	// The title bar and border the window had around its contents, roughly
	const int TitleHeight = 30;

	const int FrameOffset = 8;
	const int NormalOffset = FrameOffset + 16;
	const int ScreenOffset = NormalOffset + 16;
	const int MaximizedOffset = ScreenOffset + 4;
	const int ScreenWidthOffset = MaximizedOffset + 2;
	const int GeometryOffset = ScreenWidthOffset + 4;
	const int Length = GeometryOffset + 16;

	public static string Write( LayoutRect rect, bool maximized )
	{
		var bytes = new byte[Length];
		BinaryPrimitives.WriteUInt32BigEndian( bytes, Magic );
		BinaryPrimitives.WriteUInt16BigEndian( bytes.AsSpan( 4 ), Version );

		WriteRect( bytes.AsSpan( FrameOffset ), rect with { Y = rect.Y - TitleHeight, Height = rect.Height + TitleHeight } );
		WriteRect( bytes.AsSpan( NormalOffset ), rect );
		bytes[MaximizedOffset] = maximized ? (byte)1 : (byte)0;
		BinaryPrimitives.WriteInt32BigEndian( bytes.AsSpan( ScreenWidthOffset ), (int)ScreenWidth( rect ) );
		WriteRect( bytes.AsSpan( GeometryOffset ), rect );

		return Convert.ToHexStringLower( bytes );
	}

	static float ScreenWidth( Rect rect ) => (ScreenUnits.ScreenContaining( rect.Center ) ?? ScreenUnits.Screens[0]).Bounds.Width;

	public static bool TryRead( string text, out LayoutRect rect, out bool maximized )
	{
		rect = default;
		maximized = false;

		var bytes = FromHex( text );
		if ( bytes.Length <= MaximizedOffset || BinaryPrimitives.ReadUInt32BigEndian( bytes ) != Magic ) return false;

		rect = ReadRect( bytes.AsSpan( NormalOffset ) );
		maximized = bytes[MaximizedOffset] != 0;
		return rect.Width > 0 && rect.Height > 0;
	}

	static byte[] FromHex( string text )
	{
		var digits = string.Concat( text.Where( static x => !char.IsWhiteSpace( x ) ) );

		try
		{
			return Convert.FromHexString( digits );
		}
		catch ( FormatException )
		{
			return [];
		}
	}

	// The right and bottom are the last unit inside it
	static void WriteRect( Span<byte> bytes, LayoutRect rect )
	{
		BinaryPrimitives.WriteInt32BigEndian( bytes, rect.X );
		BinaryPrimitives.WriteInt32BigEndian( bytes[4..], rect.Y );
		BinaryPrimitives.WriteInt32BigEndian( bytes[8..], rect.X + rect.Width - 1 );
		BinaryPrimitives.WriteInt32BigEndian( bytes[12..], rect.Y + rect.Height - 1 );
	}

	static LayoutRect ReadRect( ReadOnlySpan<byte> bytes )
	{
		var x = BinaryPrimitives.ReadInt32BigEndian( bytes );
		var y = BinaryPrimitives.ReadInt32BigEndian( bytes[4..] );
		var right = BinaryPrimitives.ReadInt32BigEndian( bytes[8..] );
		var bottom = BinaryPrimitives.ReadInt32BigEndian( bytes[12..] );
		return new LayoutRect( x, y, unchecked(right - x + 1), unchecked(bottom - y + 1) );
	}
}
