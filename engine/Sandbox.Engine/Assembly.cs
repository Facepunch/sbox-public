global using Sandbox;
global using Sandbox.Diagnostics;
global using Sandbox.Physics;
global using Sandbox.Tasks;
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalSystemNamespace;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo( "Sandbox.Test.Unit" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Integration" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.NetSim" )]
[assembly: InternalsVisibleTo( "Sandbox.GameInstance" )]
[assembly: InternalsVisibleTo( "Sandbox.Tools" )]
[assembly: InternalsVisibleTo( "Sandbox.Menu" )]
[assembly: InternalsVisibleTo( "Sandbox.AppSystem" )]
[assembly: InternalsVisibleTo( "ProjectBuild" )]
[assembly: InternalsVisibleTo( "ShaderCompiler" )]
[assembly: InternalsVisibleTo( "Sandbox.Mounting.Test" )]
[assembly: InternalsVisibleTo( "sbox-launcher" )]
[assembly: InternalsVisibleTo( "panelgallery" )]
[assembly: InternalsVisibleTo( "borealislab" )]
[assembly: InternalsVisibleTo( "Borealis" )]
[assembly: InternalsVisibleTo( "Sandbox.Rendering" )]
[assembly: InternalsVisibleTo( "sbox-server" )]
[assembly: InternalsVisibleTo( "sbox-dev" )]
[assembly: InternalsVisibleTo( "sbox" )]
[assembly: InternalsVisibleTo( "sbox-standalone" )]
[assembly: InternalsVisibleTo( "benchmark" )]

[assembly: TasksPersistOnContextReset]

// Moved filesystem to its own assembly
[assembly: TypeForwardedTo( typeof( BaseFileSystem ) )]
[assembly: TypeForwardedTo( typeof( FileWatch ) )]

// Drawing primitives belong below the UI and scene tiers.
[assembly: TypeForwardedTo( typeof( BlendMode ) )]
[assembly: TypeForwardedTo( typeof( ImageFormat ) )]
[assembly: TypeForwardedTo( typeof( Bitmap ) )]
[assembly: TypeForwardedTo( typeof( Resource ) )]
[assembly: TypeForwardedTo( typeof( IJsonConvert ) )]
[assembly: TypeForwardedTo( typeof( ResourceId ) )]
[assembly: TypeForwardedTo( typeof( ResourceLoadContext ) )]
[assembly: TypeForwardedTo( typeof( ResourcePublishContext ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Resources.EmbeddedResource ) )]


[assembly: TypeForwardedTo( typeof( AutoGenerateAttribute ) )]
[assembly: TypeForwardedTo( typeof( FGDTypeAttribute ) )]
[assembly: TypeForwardedTo( typeof( ResourceTypeAttribute ) )]
[assembly: TypeForwardedTo( typeof( BitFlagsAttribute ) )]
[assembly: TypeForwardedTo( typeof( AssetPathAttribute ) )]
[assembly: TypeForwardedTo( typeof( ImageAssetPathAttribute ) )]
[assembly: TypeForwardedTo( typeof( FilePathAttribute ) )]
[assembly: TypeForwardedTo( typeof( TextureImagePathAttribute ) )]
[assembly: TypeForwardedTo( typeof( MapAssetPathAttribute ) )]
[assembly: TypeForwardedTo( typeof( Texture ) )]
[assembly: TypeForwardedTo( typeof( TextureFlags ) )]
[assembly: TypeForwardedTo( typeof( TextureBuilder ) )]
[assembly: TypeForwardedTo( typeof( Texture2DBuilder ) )]
[assembly: TypeForwardedTo( typeof( Texture3DBuilder ) )]
[assembly: TypeForwardedTo( typeof( TextureCubeBuilder ) )]
[assembly: TypeForwardedTo( typeof( TextureArrayBuilder ) )]
[assembly: TypeForwardedTo( typeof( MultisampleAmount ) )]

[assembly: TypeForwardedTo( typeof( GpuBuffer ) )]
[assembly: TypeForwardedTo( typeof( GpuBuffer<> ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Rendering.SamplerState ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Rendering.FilterMode ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Rendering.TextureAddressMode ) )]

[assembly: TypeForwardedTo( typeof( RenderAttributes ) )]

[assembly: TypeForwardedTo( typeof( Shader ) )]
[assembly: TypeForwardedTo( typeof( ShaderCompileException ) )]

[assembly: TypeForwardedTo( typeof( Material ) )]

[assembly: TypeForwardedTo( typeof( Sandbox.Diagnostics.ProfileScope ) )]
[assembly: TypeForwardedTo( typeof( TaskSource ) )]
[assembly: TypeForwardedTo( typeof( GameTask ) )]
[assembly: TypeForwardedTo( typeof( MainThread ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Tasks.SyncTask ) )]
[assembly: TypeForwardedTo( typeof( Time ) )]
[assembly: TypeForwardedTo( typeof( ITagSet ) )]
[assembly: TypeForwardedTo( typeof( MouseButtons ) )]
[assembly: TypeForwardedTo( typeof( KeyboardModifiers ) )]

[assembly: TypeForwardedTo( typeof( ComputeShader ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.Diagnostics.Performance ) )]
