using Mono.Cecil;
using System.IO;
using SrmHandleKind = System.Reflection.Metadata.HandleKind;
using SrmMemberReferenceHandle = System.Reflection.Metadata.MemberReferenceHandle;
using SrmMetadataReader = System.Reflection.Metadata.MetadataReader;
using SrmMethodDefinitionHandle = System.Reflection.Metadata.MethodDefinitionHandle;
using SrmSignatureTypeCode = System.Reflection.Metadata.SignatureTypeCode;
using SrmTypeReferenceHandle = System.Reflection.Metadata.TypeReferenceHandle;

namespace Sandbox;

public static class AssemblyMetadata
{
	public struct Attribute
	{
		public string AttributeType { get; }
		public string AttributeFullName { get; }
		public object[] Arguments { get; }

		public Attribute( CustomAttribute x )
		{
			AttributeType = x.AttributeType.Name;
			AttributeFullName = x.AttributeType.FullName;
			Arguments = x.ConstructorArguments.Select( a => a.Value ).ToArray();
		}
	}

	public static Attribute[] GetCustomAttributes( byte[] assemblyData )
	{
		using var ms = new MemoryStream( assemblyData );
		using var assembly = AssemblyDefinition.ReadAssembly( ms );

		return assembly.CustomAttributes.Select( x => new Attribute( x ) ).ToArray();
	}

	/// <summary>
	/// The key and value of each <c>[assembly: AssemblyMetadata( key, value )]</c> in an assembly image, in declaration order.
	/// Unlike <see cref="GetCustomAttributes"/>, this decodes no other attribute, so it never resolves a referenced assembly,
	/// such as the framework for the enum argument of <c>DebuggableAttribute</c>.
	/// </summary>
	internal static List<KeyValuePair<string, string>> GetMetadataValues( byte[] assemblyData )
	{
		ArgumentNullException.ThrowIfNull( assemblyData );

		var image = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray( assemblyData );
		using var pe = new System.Reflection.PortableExecutable.PEReader( image );
		var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader( pe );

		var values = new List<KeyValuePair<string, string>>();
		if ( !reader.IsAssembly ) return values;

		foreach ( var handle in reader.GetAssemblyDefinition().GetCustomAttributes() )
		{
			var attribute = reader.GetCustomAttribute( handle );
			if ( !IsMetadataConstructor( reader, attribute.Constructor ) ) continue;

			var blob = reader.GetBlobReader( attribute.Value );
			if ( blob.ReadUInt16() != 1 ) continue; // prolog

			var key = blob.ReadSerializedString();
			var value = blob.ReadSerializedString();
			values.Add( new( key, value ) );
		}

		return values;
	}

	/// <summary>
	/// Whether this is the <c>System.Reflection.AssemblyMetadataAttribute( string, string )</c> constructor.
	/// </summary>
	static bool IsMetadataConstructor( SrmMetadataReader reader, System.Reflection.Metadata.EntityHandle constructor )
	{
		System.Reflection.Metadata.BlobHandle signature;
		System.Reflection.Metadata.StringHandle ns, name;

		switch ( constructor.Kind )
		{
			case SrmHandleKind.MemberReference:
				{
					var member = reader.GetMemberReference( (SrmMemberReferenceHandle)constructor );
					if ( member.Parent.Kind != SrmHandleKind.TypeReference ) return false;

					var type = reader.GetTypeReference( (SrmTypeReferenceHandle)member.Parent );
					(ns, name, signature) = (type.Namespace, type.Name, member.Signature);
					break;
				}

			case SrmHandleKind.MethodDefinition:
				{
					var method = reader.GetMethodDefinition( (SrmMethodDefinitionHandle)constructor );
					var type = reader.GetTypeDefinition( method.GetDeclaringType() );
					(ns, name, signature) = (type.Namespace, type.Name, method.Signature);
					break;
				}

			default:
				return false;
		}

		if ( !reader.StringComparer.Equals( name, "AssemblyMetadataAttribute" ) ) return false;
		if ( !reader.StringComparer.Equals( ns, "System.Reflection" ) ) return false;

		var sig = reader.GetBlobReader( signature );
		var header = sig.ReadSignatureHeader();
		if ( header.IsGeneric ) return false;
		if ( sig.ReadCompressedInteger() != 2 ) return false;
		if ( sig.ReadSignatureTypeCode() != SrmSignatureTypeCode.Void ) return false;

		return sig.ReadSignatureTypeCode() == SrmSignatureTypeCode.String
			&& sig.ReadSignatureTypeCode() == SrmSignatureTypeCode.String;
	}
}
