using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// The one place CCTV looks up a type inside the optional Y4NGZ companion assemblies.
    ///
    /// <para>Never resolve those types through an assembly-qualified
    /// <see cref="Type.GetType(string,bool)"/>. On a standalone CCTV install
    /// the companion DLLs may be absent, and every such call makes Mono run a full
    /// assembly-load probe (~5ms) that it does not negative-cache, so a bridge that
    /// re-probes on a timer costs that much every tick forever. Scanning the already-loaded assemblies asks the
    /// same question without touching the loader.</para>
    ///
    /// <para>Contracted and Ship Systems are soft BepInEx dependencies of this plugin,
    /// so the chainloader has finished with both before any CCTV code runs. Their absence
    /// from <see cref="Chainloader.PluginInfos"/> is final, and one memoized answer is
    /// enough for the whole session.</para>
    /// </summary>
    internal static partial class CompanyAssemblyBridge
    {
        internal const string CONTRACTED_PLUGIN_GUID = "com.y4ngz.company";
        internal const string SHIP_SYSTEMS_PLUGIN_GUID = Y4NGZCore.Lifecycle.ModuleHarmonyIds.ShipSystems;
        internal const string UI_PLUGIN_GUID = Y4NGZCore.Lifecycle.ModuleHarmonyIds.Ui;
        private const string ContractedAssemblyName = "Y4NGZCompany";
        private const string UiAssemblyName = "Y4NGZUI";

        private static readonly bool _contractedLoaded = Chainloader.PluginInfos.ContainsKey(CONTRACTED_PLUGIN_GUID);
        private static readonly bool _uiLoaded = Chainloader.PluginInfos.ContainsKey(UI_PLUGIN_GUID);
        private static Assembly _contractedAssembly;
        private static Assembly _uiAssembly;

        /// <summary>
        /// Resolves a type owned by the Y4NGZUI plugin (the theme/HUD substrate). Same
        /// already-loaded-assembly discipline as the others.
        /// </summary>
        internal static Type ResolveUiType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            return ResolveType(
                typeName,
                _uiLoaded,
                UI_PLUGIN_GUID,
                UiAssemblyName,
                ref _uiAssembly);
        }

        /// <summary>
        /// Resolves a type owned only by Contracted. This keeps every optional Y4NGZ lookup
        /// on the already-loaded assembly path without searching Ship Systems for types that
        /// never moved there.
        /// </summary>
        internal static Type ResolveContractedType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            return ResolveType(
                typeName,
                _contractedLoaded,
                CONTRACTED_PLUGIN_GUID,
                ContractedAssemblyName,
                ref _contractedAssembly);
        }

        // Assemblies already reported, so a lookup that repeats while one stays unreachable builds
        // nothing after its first miss.
        private static readonly HashSet<string> ShapeReported = new HashSet<string>(StringComparer.Ordinal);

        // Writes the changed-shape Warning when the plugin is loaded; the implementation reaches the
        // plugin log, which the off-engine rows that compile this file do not have.
        static partial void ReportShape(string otherGuid, string member, string effect);

        /// <summary>Returns <paramref name="member"/>, adding <paramref name="name"/> to <paramref name="missing"/> when it is null.</summary>
        internal static T Found<T>(T member, string name, List<string> missing) where T : MemberInfo
        {
            if (member == null)
                missing.Add(name);
            return member;
        }

        private static Type ResolveType(
            string typeName,
            bool pluginLoaded,
            string pluginGuid,
            string assemblyName,
            ref Assembly assembly)
        {
            if (!pluginLoaded)
                return null;

            assembly = ResolveAssembly(assembly, assemblyName);
            if (assembly == null)
            {
                if (ShapeReported.Add(assemblyName))
                    ReportShape(pluginGuid, $"the assembly {assemblyName}", "CCTV cannot read that plugin's types and runs without its integration for the session");
                return null;
            }

            try
            {
                return assembly.GetType(typeName, throwOnError: false);
            }
            catch (Exception ex)
            {
                if (ShapeReported.Add(assemblyName))
                    ReportShape(pluginGuid, $"the type {typeName} (loading it threw {ex.GetType().Name}: {ex.Message})", "CCTV cannot read that plugin's types and runs without its integration for the session");
                return null;
            }
        }

        private static Assembly ResolveAssembly(Assembly cached, string assemblyName)
        {
            if (cached != null)
                return cached;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                if (string.Equals(assemblies[i].GetName().Name, assemblyName, StringComparison.Ordinal))
                    return assemblies[i];
            }

            return null;
        }
    }
}
