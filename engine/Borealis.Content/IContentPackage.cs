namespace Borealis.Content;

/// <summary>A mounted package that supplies compiled content without exposing its storage format.</summary>
public interface IContentPackage : System.IDisposable
{
	/// <summary>Whether the package contains an entry, without reading its data.</summary>
	bool Contains( string name );

	/// <summary>Read an entire entry, or return null when it is absent.</summary>
	byte[] Read( string name );

	/// <summary>Read up to <paramref name="most"/> bytes, or return null when the entry is absent.</summary>
	byte[] ReadPrefix( string name, long most );

	/// <summary>Read an entry prefix into a rental to return with <see cref="ContentBuffers.Return"/>.</summary>
	ContentBuffer ReadPrefixPooled( string name, long most );
}
