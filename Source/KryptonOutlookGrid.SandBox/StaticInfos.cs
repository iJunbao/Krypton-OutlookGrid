using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace KryptonOutlookGrid.SandBox
{
    public static class StaticInfos
    {
        public const int _GRIDCONFIG_VERSION = 1;

        private static readonly Dictionary<string, string> PunchTypeMap = new Dictionary<string, string>()
        {
            { "Clocked In", "ID" },
            { "Clocked Out", "OD" },
            { "Back from Lunch", "IL" },
            { "Out to Lunch", "OL" }
        };

        public static string PunchType(string punchName)
        {
            if (punchName == null)
            {
                throw new ArgumentNullException(nameof(punchName));
            }

            return PunchTypeMap[punchName].ToUpperInvariant();
        }
    }
}
