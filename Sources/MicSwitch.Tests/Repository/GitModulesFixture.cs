using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Shouldly;

namespace MicSwitch.Tests.Repository
{
    /// <summary>
    ///     Guards the .gitmodules configuration. Every submodule must track its public
    ///     MythicalDepot fork - the source of the PoeEye 7za shortcut fix (0.1.12) - and
    ///     no submodule may pin a branch tip: the superproject-recorded SHAs are the
    ///     single source of truth, and branch pins drift away from them (the old
    ///     'branch = MicSwitch' tip predated the recorded pin by two years).
    /// </summary>
    [TestFixture]
    public class GitModulesFixture
    {
        private const string ForkOrg = "MythicalDepot";
        private const string LegacyOrg = "iXab3r";

        private static readonly string[] ExpectedSubmodulePaths =
        {
            "Submodules/PoeEye",
            "Submodules/PropertyBinder",
            "Submodules/gong-wpf-dragdrop"
        };

        [Test]
        public void ShouldDeclareEveryExpectedSubmodule()
        {
            //Given
            var sections = ParseGitModules();

            //When/Then
            foreach (var expected in ExpectedSubmodulePaths)
            {
                sections.ShouldContain(s => s.Path.Replace('\\', '/') == expected);
            }
        }

        [Test]
        public void ShouldTrackTheMythicalDepotForkOfEachSubmodule()
        {
            //Given
            var sections = ParseGitModules();

            //When/Then
            foreach (var section in sections)
            {
                section.Url.ShouldNotBeNull();
                var leaf = section.Path.Replace('\\', '/').Trim('/').Split('/').Last();
                section.Url.ShouldBe($"https://github.com/{ForkOrg}/{leaf}.git");
            }
        }

        [Test]
        public void ShouldNotReferenceThePreForkRepositories()
        {
            // Negative check: no url may point at the pre-fork (iXab3r) repositories
            foreach (var section in ParseGitModules())
            {
                section.Url.ShouldNotBeNull();
                section.Url.ShouldNotContain(LegacyOrg);
            }
        }

        [Test]
        public void ShouldNotPinBranchTips()
        {
            // Negative check: a 'branch' pin drifts away from the superproject-recorded SHA
            foreach (var section in ParseGitModules())
            {
                section.Branch.ShouldBeNull();
            }
        }

        private sealed class GitModuleSection
        {
            public string Path { get; set; }
            public string Url { get; set; }
            public string Branch { get; set; }
        }

        private static List<GitModuleSection> ParseGitModules()
        {
            var sections = new List<GitModuleSection>();
            GitModuleSection current = null;

            foreach (var rawLine in File.ReadAllLines(FindGitModulesPath()))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                {
                    continue;
                }

                var header = Regex.Match(line, @"^\[submodule\s+""(.+)""\]$");
                if (header.Success)
                {
                    current = new GitModuleSection { Path = header.Groups[1].Value };
                    sections.Add(current);
                    continue;
                }

                if (current == null)
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator < 0)
                {
                    continue;
                }

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                switch (key)
                {
                    case "url":
                        current.Url = value;
                        break;
                    case "branch":
                        current.Branch = value;
                        break;
                }
            }

            return sections;
        }

        private static string FindGitModulesPath()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 10 && directory != null; depth++)
            {
                var candidate = Path.Combine(directory.FullName, ".gitmodules");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            Assert.Fail("Could not locate .gitmodules by walking up from " + AppContext.BaseDirectory);
            return null;
        }
    }
}