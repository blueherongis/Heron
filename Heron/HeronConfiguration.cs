using System;
using System.Configuration;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Diagnostics;

using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Configuration.UserSecrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Heron
{
    class HeronConfig
    {
        /// <summary>
        /// Enable use of UserSecrets in order to keep keys/tokens off Github.  Before compiling copy appsettings.json to 
        /// \AppData\Roaming\Microsoft\UserSecrets\6aefc65d-9849-4d4f-b9a7-16d77517db86 and rename as secrets.json.
        /// Edit secrets.json with your own keys/tokens.
        /// Based on this approach:
        /// https://www.frakkingsweet.com/add-usersecrets-to-net-core-console-application/
        /// </summary>
        public static class ServiceProviderBuilder
        {
            public static IServiceProvider GetServiceProvider()
            {
                ///Put your secrets in the following AppData UserSecret folder
                ///Use appsetttings.json as a template for secrets.json
                ///On Windows this is under %APPDATA%, on Mac it is under ~/Library/Application Support
                var executingDirectory = HeronLocation.GetHeronFolder();
                string appDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string userSecretsFilePath = Path.Combine(appDataFolder,"Microsoft","UserSecrets","6aefc65d-9849-4d4f-b9a7-16d77517db86","secrets.json");
                string appsettingsEncrypted = Path.Combine(executingDirectory, "HeronAppSettings.json");

                ///Encrypt secrets.json on compiling machine.  Only put public keys in these secrets, not any that are should really be kept secret.
                ///In theory appsettingsEncrypt.json file can get decrypted with the key below, but if someone tries this hard, they can have the pulbic secrets.
                ///The main purpose here is to avoid committing readable secrets to GitHub.
                if (File.Exists(userSecretsFilePath))
                {
                    EncryptAppSettings(userSecretsFilePath, appsettingsEncrypted);
                }

                ///Read secrets from appsettingsEncrypted.json which is what you should ship with the compiled version of Heron
                ///appsettings.json is included in GitHub to be used as a template
                Stream jsonStream = DecryptAppSettings(appsettingsEncrypted);

                var builder = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                    .SetBasePath(executingDirectory)
                    .AddJsonFile("appsettings.json", true, false) ///false: don't watch the file for changes, see LoadKeys
                    .AddEnvironmentVariables()
                    .AddUserSecrets("6aefc65d-9849-4d4f-b9a7-16d77517db86");
                ///HeronAppSettings.json is missing from a build made without secrets.json.  Carry on without the keys in that case.
                if (jsonStream != null) builder.AddJsonStream(jsonStream);
                var configuration = builder.Build();
                var services = new ServiceCollection();

                // Try to bind configuration using the fully-qualified type name first (matches appsettings.json "Heron.HeronConfiguration").
                // Fall back to the simple type name if the section doesn't exist. This prevents null option values when
                // configuration sections use the namespace-qualified key.
                var configSection = configuration.GetSection(typeof(HeronConfiguration).FullName);
                if (configSection == null || !configSection.Exists())
                {
                    configSection = configuration.GetSection(nameof(HeronConfiguration));
                }
                services.Configure<HeronConfiguration>(configSection);
                var provider = services.BuildServiceProvider();
                return provider;
            }

            /// <summary>
            /// Enrcypt a string from a file path of fileName
            /// </summary>
            /// <param name="fileName"></param>
            /// <param name="fileNameEncrypted"></param>
            /// <returns></returns>
            public static bool EncryptAppSettings (string fileName, string fileNameEncrypted)
            {
                ///From https://docs.microsoft.com/en-us/dotnet/standard/security/encrypting-data
                bool success = false;

                try
                {
                    using (FileStream fileStream = new FileStream(fileNameEncrypted, FileMode.OpenOrCreate))
                    {
                        using (Aes aes = Aes.Create())
                        {
                            byte[] key =
                            {
                                0x16, 0x02, 0x14, 0x04, 0x12, 0x06, 0x10, 0x08,
                                0x09, 0x07, 0x11, 0x05, 0x13, 0x03, 0x15, 0x01
                            };
                            aes.Key = key;

                            byte[] iv = aes.IV;
                            fileStream.Write(iv, 0, iv.Length);

                            using (CryptoStream cryptoStream = new CryptoStream(
                                fileStream,
                                aes.CreateEncryptor(),
                                CryptoStreamMode.Write))
                            {
                                using (StreamWriter encryptWriter = new StreamWriter(cryptoStream))
                                {       
                                    encryptWriter.WriteLine(File.ReadAllText(fileName));
                                }
                            }
                        }
                        success = true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                }
                return success;
            }
        
            /// <summary>
            /// Decrypt a string from a file path of fileName
            /// </summary>
            /// <param name="fileName"></param>
            /// <returns></returns>
            public static Stream DecryptAppSettings (string fileName)
            {
                ///From https://docs.microsoft.com/en-us/dotnet/standard/security/decrypting-data
                Stream jsonStream = null;

                try
                {
                    using (FileStream fileStream = new FileStream(fileName, FileMode.Open))
                    {
                        using (Aes aes = Aes.Create())
                        {
                            byte[] iv = new byte[aes.IV.Length];
                            int numBytesToRead = aes.IV.Length;
                            int numBytesRead = 0;
                            while (numBytesToRead > 0)
                            {
                                int n = fileStream.Read(iv, numBytesRead, numBytesToRead);
                                if (n == 0) break;

                                numBytesRead += n;
                                numBytesToRead -= n;
                            }

                            byte[] key =
                            {
                                0x16, 0x02, 0x14, 0x04, 0x12, 0x06, 0x10, 0x08,
                                0x09, 0x07, 0x11, 0x05, 0x13, 0x03, 0x15, 0x01
                            };

                            using (CryptoStream cryptoStream = new CryptoStream(
                               fileStream,
                               aes.CreateDecryptor(key, iv),
                               CryptoStreamMode.Read))
                            {
                                using (StreamReader decryptReader = new StreamReader(cryptoStream))
                                {
                                    string decryptedMessage = decryptReader.ReadToEnd();
                                    var stream = new MemoryStream();
                                    var writer = new StreamWriter(stream);
                                    writer.Write(decryptedMessage);
                                    writer.Flush();
                                    stream.Position = 0;
                                    jsonStream = stream;
                                    ///Don't print decryptedMessage.  It holds the API key, and other programs can read Rhino's console.
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                }

                return jsonStream;
            }
        }

        /// <summary>
        /// Call LoadKeys() to load in secrets.  They are read once and kept, as they don't change while Rhino is running.
        /// Before, every call left something behind that watched the settings file.  When the file changed, .NET waited and read it
        /// again, sometimes on Rhino's main thread, which could hold up Rhino.
        /// </summary>
        public static void LoadKeys()
        {
            if (!string.IsNullOrEmpty(OpenTopographyAPIKey)) return;

            var services = Heron.HeronConfig.ServiceProviderBuilder.GetServiceProvider();
            var options = services.GetRequiredService<IOptions<HeronConfiguration>>();

            OpenTopographyAPIKey = options.Value.HeronOpenTopographyAPI;
        }

        public static string OpenTopographyAPIKey { get; set; }

    }
    public class HeronConfiguration
    {
        public string HeronOpenTopographyAPI { get; set; }

    }

    /// <summary>
    /// Set version and file version globally.  Used in AssemblyInfo and can be used to verify the folder location of Yak installs.
    /// https://stackoverflow.com/questions/1550249/programmatically-change-the-assemblyversion-and-assemblyfileversion-attributes
    /// </summary>
    public class HeronVersion
    {
        public const string AssemblyVer = "0.6.1";
        public const string AssemblyFileVer = "0.6.1";
    }

    public class HeronLocation
    {
        /// <summary>
        /// The folder this copy of Heron was loaded from, which also has the gdal folder.
        /// </summary>
        public static string GetHeronFolder()
        {
            string loadedFolder = GetLoadedFolder();
            if (!string.IsNullOrEmpty(loadedFolder) && Directory.Exists(Path.Combine(loadedFolder, "gdal")))
                return loadedFolder;

            string heronFolder = "";
            var asseblyFolders = Grasshopper.Folders.AssemblyFolders.Where(x => x.ToString().IndexOf("Heron", StringComparison.OrdinalIgnoreCase) >= 0);    
            foreach (var folder in asseblyFolders)
            {
                // Skip library folders that no longer exist, such as a renamed Debug folder in GrasshopperDeveloperSettings
                if (!Directory.Exists(folder.Folder))
                    continue;

                var ghas = Directory.GetFiles(folder.Folder, "*.gha", SearchOption.AllDirectories);
                foreach (var gha in ghas)
                {
                    if (FileVersionInfo.GetVersionInfo(gha).FileVersion == HeronVersion.AssemblyFileVer)
                        heronFolder = folder.Folder;
                }
            }
            // Return the loaded folder even without a gdal folder, so that the GDAL error names the path that is missing
            return string.IsNullOrEmpty(heronFolder) ? loadedFolder : heronFolder;
        }

        /// <summary>
        /// Grasshopper knows where it loaded Heron from whatever the folder is called.  The assembly itself does not
        /// when Grasshopper loads it from memory (the COFF option in GrasshopperDeveloperSettings).
        /// </summary>
        private static string GetLoadedFolder()
        {
            string location = Grasshopper.Instances.ComponentServer?.FindAssembly(new HeronInfo().Id)?.Location;
            if (string.IsNullOrEmpty(location)) location = typeof(HeronLocation).Assembly.Location;
            return string.IsNullOrEmpty(location) ? "" : Path.GetDirectoryName(location);
        }
    }

}