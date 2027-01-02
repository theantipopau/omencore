using System.IO;
using System.Windows;
using System.Windows.Markup;

namespace OmenCoreApp.Tests.Resources
{
    internal static class StyleSheet
    {
        /// <summary>
        /// Parses a resource dictionary from source. A namespace without an assembly means "this project" to the
        /// compiler; the runtime parser has no such project, so it gets the assembly name here.
        /// </summary>
        public static ResourceDictionary Parse(string path) => (ResourceDictionary)XamlReader.Parse(
            File.ReadAllText(path).Replace("\"clr-namespace:OmenCore.Utils\"", "\"clr-namespace:OmenCore.Utils;assembly=OmenCore\""));
    }
}
