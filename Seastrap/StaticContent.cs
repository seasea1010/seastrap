using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Seastrap
{
    internal class StaticContent
    {
        public const string WebsiteBase = "https://corestrap.app";
        // public const string WebsiteBase = "http://localhost:4321";

        public const string RobloxGroupURL = "https://www.roblox.com/communities/32380007/Corestrap";

        public const string DiscordURL = "https://discord.gg/nKjV3mGq6R";

        // Tide is distributed from its own repository, not from the upstream
        // website, so user-facing download links must point there
        public const string DownloadURL = "https://github.com/seasea1010/seastrap";

        public const string NewsfeedURL = $"{WebsiteBase}/newsletter/rss.xml";

        public const string NewsURL = $"{WebsiteBase}/newsletter/";
    }
}

