using Furion;
using System.Reflection;

namespace web_core_V2.Web.Entry
{
    public class SingleFilePublish : ISingleFilePublish
    {
        public Assembly[] IncludeAssemblies()
        {
            return Array.Empty<Assembly>();
        }

        public string[] IncludeAssemblyNames()
        {
            return new[]
            {
                "web_core_V2.Application",
                "web_core_V2.Core",
                "web_core_V2.Web.Core"
            };
        }
    }
}