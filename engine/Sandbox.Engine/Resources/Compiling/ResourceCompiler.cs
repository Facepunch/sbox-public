using System.Text.Json.Serialization;

namespace Sandbox.Resources;

/// <summary>
/// Takes the "source" of a resource and creates a compiled version. The compiled version
/// can create a number of child resources and store binary data.
/// </summary>
[Expose]
public abstract partial class ResourceCompiler
{
	[JsonIgnore]
	public ResourceCompileContext Context { get; private set; }

	protected ResourceCompiler() { }

	internal void SetContext( ResourceCompileContext context )
	{
		Context = context;
	}

	internal bool CompileEmbeddedInternal( ref EmbeddedResource json )
	{
		try
		{
			return CompileEmbedded( ref json );
		}
		catch ( System.Exception e )
		{
			Context.Fail( $"Exception when compiling an embedded resource: {e}" );
			return false;
		}
	}

	protected virtual bool CompileEmbedded( ref EmbeddedResource json )
	{
		return false;
	}

	// Native child compiles share the caller's filesystem and compiler state.
	// Pump only this compile's continuations, never editor frames or other jobs.
	internal bool CompileInternal() => AsyncPump.RunSynchronously( CompileInternalAsync );

	internal async Task<bool> CompileInternalAsync()
	{
		try
		{
			return await Compile();
		}
		catch ( System.Exception e )
		{
			// Failed rather than not handled: what the compiler did so far mustn't be finished by the built-in compiler
			Context.Fail( $"Exception when compiling resource: {e}" );
			return true;
		}
	}

	protected abstract Task<bool> Compile();

	/// <summary>
	/// Mark a ResourceCompiler. This is used to identify the compiler for a specific file extension, or compiler.
	/// </summary>
	[AttributeUsage( AttributeTargets.Class, AllowMultiple = true )]
	public sealed class ResourceIdentityAttribute : System.Attribute
	{
		public string Name { get; set; }

		public ResourceIdentityAttribute( string name )
		{
			Name = name;
		}
	}

	/// <summary>
	/// Marks a compiler that never reads compiled outputs of other assets, so the content builder does not need to
	/// describe its sources before scheduling them.
	/// </summary>
	[AttributeUsage( AttributeTargets.Class )]
	internal sealed class NoCompiledReadsAttribute : System.Attribute;

}
