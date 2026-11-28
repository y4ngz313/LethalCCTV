using System;
using System.IO;

namespace Y4NGZCompany.Facility.Interior
{
    /// <summary>
    /// Unity-free rule that resolves a short asset name to a bundle container address: the address's
    /// file name without extension, compared ignoring case. Shared by <see cref="CctvFixtureAssets"/>
    /// and the bundle regression rows so the rows judge the shipped bundle by the production rule.
    /// </summary>
    internal static class CctvFixtureAddress
    {
        internal static string ShortNameOf(string containerPath) => Path.GetFileNameWithoutExtension(containerPath);

        internal static bool Matches(string containerPath, string shortName) =>
            string.Equals(ShortNameOf(containerPath), shortName, StringComparison.OrdinalIgnoreCase);
    }
}
