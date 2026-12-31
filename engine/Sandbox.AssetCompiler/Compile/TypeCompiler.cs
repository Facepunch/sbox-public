namespace Sandbox.AssetCompiler;

/// <summary>The compile can't go on. The message says what's wrong with the source.</summary>
public sealed class CompileException( string message, Exception inner = null ) : Exception( message, inner );

/// <summary>
/// Compiles one type of asset. One instance compiles many assets, several at a time, so it keeps nothing between them.
/// </summary>
public abstract class TypeCompiler
{
	/// <summary>What assettypes.txt and compiled files call it ("CompileTexture").</summary>
	public abstract string Identifier { get; }

	/// <summary>The type it makes, as its files are named without their _c ("vtex").</summary>
	public abstract string Extension { get; }

	/// <summary>Other source files that compile to it ("wav").</summary>
	public virtual IReadOnlyList<string> SourceExtensions => [];

	/// <summary>
	/// Version numbers of what every compile of this type goes through, by name. Raising one compiles its assets again.
	/// </summary>
	public abstract IReadOnlyList<(string Name, uint Version)> Versions { get; }

	/// <summary>
	/// What a dependency an older compile registered (<see cref="CompileContext.AddSpecial"/>) comes to now. Null for one
	/// this compiler doesn't know, which makes the compiled file out of date.
	/// </summary>
	public virtual uint? Fingerprint( string name, uint data )
	{
		foreach ( var (known, version) in Versions )
		{
			if ( known == name ) return version;
		}
		return null;
	}

	/// <summary>
	/// Compiles the asset, or only says what other assets' compiled files it would read (<see cref="CompileContext.Describing"/>).
	/// Throws <see cref="CompileException"/> for a source it can't compile.
	/// </summary>
	public abstract void Compile( CompileContext context );
}
