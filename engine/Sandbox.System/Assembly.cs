global using System;
global using System.Collections.Generic;
global using System.Diagnostics;
global using System.Linq;
global using System.Text;
global using System.Text.Json;
global using static Sandbox.Internal.GlobalSystemNamespace;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo( "Sandbox.Test.Unit" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Integration" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.NetSim" )]
[assembly: InternalsVisibleTo( "Borealis.Test" )]
[assembly: InternalsVisibleTo( "Benchmark" )]

[assembly: InternalsVisibleTo( "Sandbox.AssetCompiler" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.AssetCompiler" )]

[assembly: InternalsVisibleTo( "Sandbox.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Compiling" )]
[assembly: InternalsVisibleTo( "Sandbox.Graphics" )]
[assembly: InternalsVisibleTo( "Sandbox.Mounting" )]
[assembly: InternalsVisibleTo( "Sandbox.Tools" )]
[assembly: InternalsVisibleTo( "Sandbox.Bind" )]
[assembly: InternalsVisibleTo( "Sandbox.Reflection" )]
[assembly: InternalsVisibleTo( "Sandbox.Hotload" )]
[assembly: InternalsVisibleTo( "Sandbox.Menu" )]
[assembly: InternalsVisibleTo( "Sandbox.GameInstance" )]
[assembly: InternalsVisibleTo( "Facepunch.Interopgen" )]
[assembly: InternalsVisibleTo( "Sandbox.AppSystem" )]
[assembly: InternalsVisibleTo( "Borealis" )]
[assembly: InternalsVisibleTo( "Sandbox.Rendering" )]
[assembly: InternalsVisibleTo( "borealislab" )]
[assembly: InternalsVisibleTo( "Sbox-Server" )]

[assembly: TasksPersistOnContextReset]

[assembly: InternalsVisibleTo( "ProjectBuild" )]
[assembly: InternalsVisibleTo( "Sandbox.UI" )]

[assembly: InternalsVisibleTo( "Sandbox.Projects" )]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.Desktop" )]

[assembly: InternalsVisibleTo( "sbox-launcher" )]
[assembly: InternalsVisibleTo( "CrashWindow" )]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.Desktop.Test" )]
