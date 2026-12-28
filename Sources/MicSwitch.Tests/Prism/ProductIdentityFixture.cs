using System.Reflection;
using MicSwitch.Prism;
using NUnit.Framework;
using Shouldly;

namespace MicSwitch.Tests.Prism
{
    /// <summary>
    ///     Guards the product identity after the MicSwitch-Revamped -&gt; MicSwitch-Redux rename.
    ///     <see cref="AssemblyProductAttribute"/> is not cosmetic: PoeShared's <c>AppArguments</c>
    ///     derives <c>AppName</c> from it, and AppName drives the %APPDATA% / %LOCALAPPDATA%
    ///     folders, the log file names, the "Run at login" registry value and - via
    ///     <c>ApplicationUpdaterModel</c> - the launcher exe path "<c>{AppName}.exe</c>", which is
    ///     why the assembly (exe) name has to match the product attribute exactly. The update feed
    ///     URI must point at the current repository; the removed old repository must not survive in
    ///     any of these identities.
    /// </summary>
    [TestFixture]
    public class ProductIdentityFixture
    {
        [Test]
        public void AssemblyProductShouldCarryTheCurrentName()
        {
            var product = typeof(App).Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;

            product.ShouldBe("MicSwitch-Redux");
            // negative: the pre-rename product name must not survive in the identity
            product.ShouldNotBe("MicSwitch-Revamped");
        }

        [Test]
        public void AssemblyNameShouldMatchTheProductSoTheLauncherExeResolves()
        {
            // Squirrel's ApplicationUpdaterModel launches "<AppName>.exe" from the app root and
            // AppName comes from the product attribute - a mismatch breaks the updater's restart.
            var assemblyName = typeof(App).Assembly.GetName().Name;
            var product = typeof(App).Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;

            assemblyName.ShouldBe(product);
            assemblyName.ShouldBe("MicSwitch-Redux");
        }

        [Test]
        public void UpdateFeedShouldPointToTheCurrentRepository()
        {
            var sources = UpdateSettings.WellKnownUpdateSources;

            sources.ShouldNotBeEmpty();
            sources[0].Uris.ShouldContain("https://github.com/MythicalAura/MicSwitch-Redux");
            // negative: no update source may still point at the removed old repository
            foreach (var source in sources)
            {
                foreach (var uri in source.Uris)
                {
                    uri.ShouldNotContain("MicSwitch-Revamped");
                }
            }
        }
    }
}
