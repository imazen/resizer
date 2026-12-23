// Copyright (c) 2012 Jason Morse
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files
// (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify,
// merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES
// OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
// CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using GhostscriptNET = global::Ghostscript.NET;
using GhostscriptNETProcessor = global::Ghostscript.NET.Processor;

namespace ImageResizer.Plugins.PdfRenderer.Ghostscript
{
    /// <summary>
    ///   Provides a managed interface to Ghostscript API via Ghostscript.NET.
    /// </summary>
    /// <seealso href = "http://ghostscript.com/doc/current/API.htm" />
    public class GhostscriptEngine
    {
        private static readonly object _syncObject = new object();
        private static readonly object _versionCacheLock = new object();
        private static GhostscriptNET.GhostscriptVersionInfo _cachedVersionInfo;

        private static string ExpectedDllName
        {
            get { return Environment.Is64BitProcess ? "gsdll64.dll" : "gsdll32.dll"; }
        }

        public static string NativeFileName
        {
            get
            {
                var versionInfo = GetVersionInfo();
                return versionInfo != null ? versionInfo.DllPath : ExpectedDllName;
            }
        }

        /// <summary>
        ///   Get the Ghostscript native library version number.
        /// </summary>
        /// <value>
        ///   Native library version number, if available, otherwise null.
        /// </value>
        public static Version NativeVersion
        {
            get
            {
                var versionInfo = GetVersionInfo();
                return versionInfo != null ? versionInfo.Version : null;
            }
        }

        /// <summary>
        ///   Determines if the Ghostscript engine is available.
        /// </summary>
        /// <returns>
        ///   True if the Ghostscript engine is available, otherwise false.
        /// </returns>
        /// <remarks>
        ///   If the Ghostscript engine is not available, it's typically because the native Ghostscript library cannot
        ///   be found or has a version that is lower than 9.
        /// </remarks>
        public static bool IsAvailable()
        {
            var versionInfo = GetVersionInfo();
            if(versionInfo == null)
            {
                return false;
            }

            Version version = versionInfo.Version;
            return version == null || version.Major == 0 || version.Major >= 9;
        }

        [SuppressMessage("Microsoft.Performance", "CA1822:MarkMembersAsStatic", Justification = "Intended to be member method.")]
        public string Execute(GhostscriptSettings settings)
        {
            if(settings == null)
            {
                throw new ArgumentNullException("settings");
            }

            // Flatten settings into Ghostscript arguments.
            // Keep an unmodified copy for exception diagnostics because Ghostscript.NET mutates the array in-place.
            string[] originalArguments = GetArguments(settings);
            string[] processArguments = (string[])originalArguments.Clone();

            string output;

            // NOTE: Ghostscript supports only one instance per process
            lock(_syncObject)
            {
                var versionInfo = GetVersionInfo();
                if(versionInfo == null)
                {
                    throw new GhostscriptException("Ghostscript is not installed or could not be found.");
                }

                var stdIO = new OutputCapturingStdIO();
                using(var processor = new GhostscriptNETProcessor.GhostscriptProcessor(versionInfo, false))
                {
                    try
                    {
                        processor.Process(processArguments, stdIO);
                    }
                    catch(GhostscriptNET.GhostscriptException ex)
                    {
                        string capturedOutput = stdIO.OutputBuilder.ToString();
                        string capturedError = stdIO.ErrorBuilder.ToString();

                        string message = string.IsNullOrEmpty(capturedOutput) ? capturedError : capturedOutput;
                        if(string.IsNullOrEmpty(message))
                        {
                            message = ex.Message;
                        }

                        var exception = new GhostscriptException(message, ex);
                        exception.Data["args"] = originalArguments;
                        exception.Data["stderr"] = capturedError;
                        throw exception;
                    }
                }

                output = stdIO.OutputBuilder.ToString();
            }

            return output;
        }

        private static string[] GetArguments(GhostscriptSettings settings)
        {
            // Flatten Ghostscript engine settings into string array
            // - first argument ignored (argv[0])
            // - input path as last argument
            List<string> argumentItems = new List<string> { string.Empty };
            foreach(string key in settings.AllKeys)
            {
                string[] values = settings.GetValues(key);
                if(values == null)
                {
                    // No value
                    argumentItems.Add(key);
                }
                else
                {
                    IEnumerable<string> items = values.Select(value => string.Concat(key, value));
                    argumentItems.AddRange(items);
                }
            }
            return argumentItems.ToArray();
        }

        private static GhostscriptNET.GhostscriptVersionInfo GetVersionInfo()
        {
            lock(_versionCacheLock)
            {
                if(_cachedVersionInfo != null)
                {
                    if(!string.IsNullOrEmpty(_cachedVersionInfo.DllPath) && File.Exists(_cachedVersionInfo.DllPath))
                    {
                        return _cachedVersionInfo;
                    }

                    // Cached DLL no longer exists (e.g. Ghostscript uninstalled or moved); re-discover
                    _cachedVersionInfo = null;
                }

                var discovered = DiscoverVersionInfo();
                if(discovered != null)
                {
                    _cachedVersionInfo = discovered;
                }

                return discovered;
            }
        }

        private static GhostscriptNET.GhostscriptVersionInfo DiscoverVersionInfo()
        {
            string dllName = ExpectedDllName;

            // 1. Standard HKLM Windows registry lookup via Ghostscript.NET
            var fromHklm = FindFromGhostscriptNetRegistry();
            if(fromHklm != null)
            {
                return fromHklm;
            }

            // 2. Per-user HKCU Windows registry lookup (e.g. Scoop non-global installs)
            var fromHkcu = FindFromRegistryHive(RegistryHive.CurrentUser);
            if(fromHkcu != null)
            {
                return fromHkcu;
            }

            // 3. Application / assembly directory
            var fromAppDir = FindInApplicationDirectories(dllName);
            if(fromAppDir != null)
            {
                return fromAppDir;
            }

            // 4. PATH environment variable (e.g. Scoop bin/lib on PATH, portable/CI installs)
            var fromPath = FindInPathEnvironment(dllName);
            if(fromPath != null)
            {
                return fromPath;
            }

            // 5. Standard installation directories (Program Files\gs, C:\gs, Scoop default directories)
            var fromStandardDirs = FindInStandardInstallDirectories(dllName);
            if(fromStandardDirs != null)
            {
                return fromStandardDirs;
            }

            return null;
        }

        private static GhostscriptNET.GhostscriptVersionInfo FindFromGhostscriptNetRegistry()
        {
            try
            {
                var versions = GhostscriptNET.GhostscriptVersionInfo.GetInstalledVersions();
                if(versions == null || versions.Count == 0)
                {
                    return null;
                }

                GhostscriptNET.GhostscriptVersionInfo best = null;
                foreach(var candidate in versions)
                {
                    if(candidate == null || string.IsNullOrEmpty(candidate.DllPath))
                    {
                        continue;
                    }

                    var validated = TryCreateVersionInfo(candidate.DllPath, candidate.Version, candidate.LibPath, candidate.LicenseType);
                    if(validated == null)
                    {
                        continue;
                    }

                    if(best == null || CompareCandidates(validated, best) > 0)
                    {
                        best = validated;
                    }
                }

                return best;
            }
            catch
            {
                return null;
            }
        }

        private static GhostscriptNET.GhostscriptVersionInfo FindFromRegistryHive(RegistryHive hive)
        {
            var licenseKeys = new[]
            {
                new KeyValuePair<string, GhostscriptNET.GhostscriptLicense>("SOFTWARE\\GPL Ghostscript", GhostscriptNET.GhostscriptLicense.GPL),
                new KeyValuePair<string, GhostscriptNET.GhostscriptLicense>("SOFTWARE\\Artifex Ghostscript", GhostscriptNET.GhostscriptLicense.Artifex),
                new KeyValuePair<string, GhostscriptNET.GhostscriptLicense>("SOFTWARE\\AFPL Ghostscript", GhostscriptNET.GhostscriptLicense.AFPL)
            };

            RegistryView view = Environment.Is64BitProcess ? RegistryView.Registry64 : RegistryView.Registry32;
            GhostscriptNET.GhostscriptVersionInfo best = null;

            try
            {
                using(RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                {
                    foreach(var entry in licenseKeys)
                    {
                        using(RegistryKey gsKey = baseKey.OpenSubKey(entry.Key))
                        {
                            if(gsKey == null)
                            {
                                continue;
                            }

                            foreach(string subKeyName in gsKey.GetSubKeyNames())
                            {
                                try
                                {
                                    using(RegistryKey verKey = gsKey.OpenSubKey(subKeyName))
                                    {
                                        if(verKey == null)
                                        {
                                            continue;
                                        }

                                        string gsDll = verKey.GetValue("GS_DLL") as string;
                                        string gsLib = verKey.GetValue("GS_LIB") as string;
                                        Version parsedVersion = TryParseVersion(subKeyName);

                                        var validated = TryCreateVersionInfo(gsDll, parsedVersion, gsLib, entry.Value);
                                        if(validated != null && (best == null || CompareCandidates(validated, best) > 0))
                                        {
                                            best = validated;
                                        }
                                    }
                                }
                                catch
                                {
                                    // Skip unreadable subkey
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                return null;
            }

            return best;
        }

        private static GhostscriptNET.GhostscriptVersionInfo FindInApplicationDirectories(string dllName)
        {
            var probeDirs = new List<string>();
            try
            {
                string assemblyDir = Path.GetDirectoryName(typeof(GhostscriptEngine).Assembly.Location);
                if(!string.IsNullOrEmpty(assemblyDir))
                {
                    probeDirs.Add(assemblyDir);
                }
            }
            catch
            {
                // Ignore dynamic/in-memory assembly location failures
            }

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if(!string.IsNullOrEmpty(baseDir))
                {
                    probeDirs.Add(baseDir);
                }
            }
            catch
            {
                // Ignore
            }

            foreach(string dir in probeDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var found = TryCreateVersionInfo(Path.Combine(dir, dllName));
                if(found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static GhostscriptNET.GhostscriptVersionInfo FindInPathEnvironment(string dllName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if(string.IsNullOrEmpty(pathEnv))
            {
                return null;
            }

            string[] entries = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            foreach(string rawEntry in entries)
            {
                string dir = rawEntry.Trim().Trim('"');
                if(string.IsNullOrEmpty(dir))
                {
                    continue;
                }

                try
                {
                    // Direct match (e.g. $(scoop prefix ghostscript)\bin on PATH)
                    var found = TryCreateVersionInfo(Path.Combine(dir, dllName));
                    if(found != null)
                    {
                        return found;
                    }

                    // Scoop's ghostscript manifest adds ...\lib to PATH; check sibling ...\bin
                    string trimmedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if(string.Equals(Path.GetFileName(trimmedDir), "lib", StringComparison.OrdinalIgnoreCase))
                    {
                        string parentDir = Path.GetDirectoryName(trimmedDir);
                        if(!string.IsNullOrEmpty(parentDir))
                        {
                            found = TryCreateVersionInfo(Path.Combine(parentDir, "bin", dllName));
                            if(found != null)
                            {
                                return found;
                            }
                        }
                    }
                }
                catch
                {
                    // Skip malformed PATH entries
                }
            }

            return null;
        }

        private static GhostscriptNET.GhostscriptVersionInfo FindInStandardInstallDirectories(string dllName)
        {
            GhostscriptNET.GhostscriptVersionInfo best = null;

            // Check Scoop default per-user and global paths
            var directCandidates = new List<string>();
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if(!string.IsNullOrEmpty(userProfile))
                {
                    directCandidates.Add(Path.Combine(userProfile, "scoop", "apps", "ghostscript", "current", "bin", dllName));
                }
            }
            catch
            {
                // Ignore
            }

            try
            {
                string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if(!string.IsNullOrEmpty(programData))
                {
                    directCandidates.Add(Path.Combine(programData, "scoop", "apps", "ghostscript", "current", "bin", dllName));
                }
            }
            catch
            {
                // Ignore
            }

            foreach(string candidatePath in directCandidates)
            {
                var found = TryCreateVersionInfo(candidatePath);
                if(found != null && (best == null || CompareCandidates(found, best) > 0))
                {
                    best = found;
                }
            }

            // Check standard Ghostscript installer roots (Program Files\gs\gs*\bin and C:\gs\gs*\bin)
            var gsRoots = new List<string>();
            try
            {
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if(!string.IsNullOrEmpty(programFiles))
                {
                    gsRoots.Add(Path.Combine(programFiles, "gs"));
                }
            }
            catch
            {
                // Ignore
            }

            gsRoots.Add(@"C:\gs");

            foreach(string root in gsRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if(!Directory.Exists(root))
                    {
                        continue;
                    }

                    foreach(string versionDir in Directory.GetDirectories(root, "gs*"))
                    {
                        string candidatePath = Path.Combine(versionDir, "bin", dllName);
                        var found = TryCreateVersionInfo(candidatePath);
                        if(found != null && (best == null || CompareCandidates(found, best) > 0))
                        {
                            best = found;
                        }
                    }
                }
                catch
                {
                    // Skip inaccessible directory
                }
            }

            return best;
        }

        private static GhostscriptNET.GhostscriptVersionInfo TryCreateVersionInfo(
            string dllPath,
            Version knownVersion = null,
            string libPath = null,
            GhostscriptNET.GhostscriptLicense license = GhostscriptNET.GhostscriptLicense.GPL)
        {
            if(string.IsNullOrWhiteSpace(dllPath))
            {
                return null;
            }

            try
            {
                string fullPath = Path.GetFullPath(dllPath);
                if(!File.Exists(fullPath))
                {
                    return null;
                }

                // Ensure native library architecture matches the current process
                if(!IsCompatibleArchitecture(fullPath))
                {
                    return null;
                }

                Version version = (knownVersion != null && knownVersion.Major > 0)
                    ? knownVersion
                    : DetectDllVersion(fullPath);

                string resolvedLibPath = libPath;
                if(string.IsNullOrEmpty(resolvedLibPath))
                {
                    resolvedLibPath = InferLibPath(fullPath);
                }

                return new GhostscriptNET.GhostscriptVersionInfo(version, fullPath, resolvedLibPath, license);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsCompatibleArchitecture(string dllPath)
        {
            try
            {
                using(FileStream fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using(BinaryReader reader = new BinaryReader(fs))
                {
                    if(fs.Length < 64)
                    {
                        return false;
                    }

                    // Check DOS MZ signature
                    if(reader.ReadUInt16() != 0x5A4D)
                    {
                        return false;
                    }

                    fs.Position = 0x3C;
                    int peOffset = reader.ReadInt32();
                    if(peOffset < 0 || peOffset + 6 > fs.Length)
                    {
                        return false;
                    }

                    fs.Position = peOffset;
                    // Check PE\0\0 signature
                    if(reader.ReadUInt32() != 0x00004550)
                    {
                        return false;
                    }

                    ushort machine = reader.ReadUInt16();
                    bool is64BitDll = (machine == 0x8664 || machine == 0xAA64 || machine == 0x0200);
                    return is64BitDll == Environment.Is64BitProcess;
                }
            }
            catch
            {
                return false;
            }
        }

        private static Version DetectDllVersion(string dllPath)
        {
            try
            {
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(dllPath);
                if(fvi.FileMajorPart > 0)
                {
                    return new Version(fvi.FileMajorPart, fvi.FileMinorPart, fvi.FileBuildPart);
                }

                Version parsed = TryParseVersion(fvi.ProductVersion) ?? TryParseVersion(fvi.FileVersion);
                if(parsed != null)
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall back to directory name inspection
            }

            try
            {
                // Check parent directory names (e.g. ...\gs10.08.1\bin\gsdll64.dll or ...\10.08.1\bin\gsdll64.dll)
                DirectoryInfo dir = new FileInfo(dllPath).Directory;
                for(int depth = 0; depth < 3 && dir != null; depth++, dir = dir.Parent)
                {
                    Version parsed = TryParseVersion(dir.Name);
                    if(parsed != null)
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // Ignore
            }

            return new Version(0, 0);
        }

        private static string InferLibPath(string dllPath)
        {
            try
            {
                string binDir = Path.GetDirectoryName(dllPath);
                if(string.IsNullOrEmpty(binDir))
                {
                    return string.Empty;
                }

                string rootDir = Path.GetDirectoryName(binDir);
                if(string.IsNullOrEmpty(rootDir))
                {
                    return string.Empty;
                }

                var libDirs = new List<string>();
                string libDir = Path.Combine(rootDir, "lib");
                string fontsDir = Path.Combine(rootDir, "fonts");
                if(Directory.Exists(libDir))
                {
                    libDirs.Add(libDir);
                }
                if(Directory.Exists(fontsDir))
                {
                    libDirs.Add(fontsDir);
                }

                return string.Join(Path.PathSeparator.ToString(CultureInfo.InvariantCulture), libDirs);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static Version TryParseVersion(string text)
        {
            if(string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string trimmed = text.Trim();
            if(trimmed.StartsWith("gs", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(2);
            }

            Version version;
            if(Version.TryParse(trimmed, out version) && version.Major > 0)
            {
                return version;
            }

            return null;
        }

        private static int CompareCandidates(GhostscriptNET.GhostscriptVersionInfo a, GhostscriptNET.GhostscriptVersionInfo b)
        {
            Version va = a.Version ?? new Version(0, 0);
            Version vb = b.Version ?? new Version(0, 0);
            int cmp = va.CompareTo(vb);
            if(cmp != 0)
            {
                return cmp;
            }

            // Prefer GPL if versions are equal
            if(a.LicenseType == GhostscriptNET.GhostscriptLicense.GPL && b.LicenseType != GhostscriptNET.GhostscriptLicense.GPL)
            {
                return 1;
            }
            if(b.LicenseType == GhostscriptNET.GhostscriptLicense.GPL && a.LicenseType != GhostscriptNET.GhostscriptLicense.GPL)
            {
                return -1;
            }

            return 0;
        }

        private class OutputCapturingStdIO : GhostscriptNET.GhostscriptStdIO
        {
            public StringBuilder OutputBuilder { get; } = new StringBuilder();
            public StringBuilder ErrorBuilder { get; } = new StringBuilder();

            public OutputCapturingStdIO() : base(false, true, true) { }

            public override void StdIn(out string input, int count) { input = null; }
            public override void StdOut(string output) { OutputBuilder.Append(output); }
            public override void StdError(string error) { ErrorBuilder.Append(error); }
        }
    }
}
