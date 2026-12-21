using Grasshopper.Kernel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// General Information about an assembly is controlled through the following 
// set of attributes. Change these attribute values to modify the information
// associated with an assembly.
[assembly: AssemblyTitle("Heron")]
[assembly: AssemblyDescription("")]
[assembly: AssemblyConfiguration("")]
[assembly: AssemblyCompany("")]
[assembly: AssemblyProduct("Heron")]
[assembly: AssemblyCopyright("Copyright ©  2025")]
[assembly: AssemblyTrademark("")]
[assembly: AssemblyCulture("")]

// Force Grasshopper to load this assembly directly, rather than using the default lazy loading. This is necessary for the assembly to be loaded in time for the Grasshopper plugin to work properly.
// Note: This may cause a longer startup time for Grasshopper, but it ensures that the plugin is available when needed.
// https://discourse.mcneel.com/t/coff-and-grasshoppper/74883/15?u=brian_washburn
[assembly: GH_Loading(GH_LoadingDemand.ForceDirect)]

// Setting ComVisible to false makes the types in this assembly not visible 
// to COM components.  If you need to access a type in this assembly from 
// COM, set the ComVisible attribute to true on that type.
[assembly: ComVisible(false)]

// The following GUID is for the ID of the typelib if this project is exposed to COM
[assembly: Guid("ac46f274-cd33-445b-9347-1dd45a437f88")]

// Version information for an assembly consists of the following four values:
//
//      Major Version
//      Minor Version 
//      Build Number
//      Revision
//
// You can specify all the values or you can default the Build and Revision Numbers 
// by using the '*' as shown below:
// [assembly: AssemblyVersion("1.0.*")]
[assembly: AssemblyVersion(Heron.HeronVersion.AssemblyVer)]
[assembly: AssemblyFileVersion(Heron.HeronVersion.AssemblyFileVer)]

// GenerateAssemblyInfo is off, so .NET does not add this itself. Without it every Windows call gets warning CA1416.
#if WINDOWS
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows7.0")]
#endif
