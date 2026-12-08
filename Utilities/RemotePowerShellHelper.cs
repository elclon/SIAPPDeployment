using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Renci.SshNet;

namespace SIAPPDeployment.Utilities
{
    public static class RemotePowerShellHelper
    {
        public sealed record RemoteCommandResult(int ExitStatus, string Result, string Error);

        public static async Task<RemoteCommandResult> ExecuteScriptAsync(ConnectionInfo connectionInfo, string remoteTempDir, string script)
        {
            string winTempDir = (remoteTempDir ?? @"C:\SIAPP\temp").Replace("/", "\\").TrimEnd('\\');
            string fileName = $"siapp_ps_{Guid.NewGuid():N}.ps1";
            string remoteScriptPath = $"{winTempDir}\\{fileName}";

            // UTF-8 con BOM para que Windows PowerShell 5.1 interprete tildes y caracteres especiales correctamente
            byte[] scriptBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(script);

            using var ssh = new SshClient(connectionInfo);
            await Task.Run(() => ssh.Connect());

            try
            {
                // Asegurar que la carpeta temporal remota exista
                await Task.Run(() =>
                {
                    var mkdirCmd = ssh.CreateCommand($"powershell -NoProfile -NonInteractive -Command \"New-Item -ItemType Directory -Force -Path '{winTempDir.Replace("'", "''")}' | Out-Null\"");
                    mkdirCmd.Execute();
                });

                // Subir script .ps1 por SCP (con fallback a SFTP), evitando el límite de 8191 caracteres de cmd.exe
                await UploadScriptBytesAsync(connectionInfo, remoteScriptPath, scriptBytes);

                // Ejecutar archivo .ps1 con comando corto (< 150 caracteres)
                string commandText = $"powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{remoteScriptPath}\"";
                return await Task.Run(() =>
                {
                    var cmd = ssh.CreateCommand(commandText);
                    cmd.Execute();
                    return new RemoteCommandResult(cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
                });
            }
            finally
            {
                try
                {
                    if (ssh.IsConnected)
                    {
                        await Task.Run(() =>
                        {
                            var cleanupCmd = ssh.CreateCommand($"powershell -NoProfile -NonInteractive -Command \"Remove-Item -LiteralPath '{remoteScriptPath.Replace("'", "''")}' -Force -ErrorAction SilentlyContinue\"");
                            cleanupCmd.Execute();
                        });
                        ssh.Disconnect();
                    }
                }
                catch
                {
                    // Ignorar errores de limpieza del archivo temporal
                }
            }
        }

        private static async Task UploadScriptBytesAsync(ConnectionInfo connectionInfo, string remoteWinPath, byte[] bytes)
        {
            bool uploaded = false;

            try
            {
                using var scp = new ScpClient(connectionInfo, RemotePathTransformation.ShellQuote);
                await Task.Run(() => scp.Connect());
                using var ms = new MemoryStream(bytes);
                string scpDest = remoteWinPath.Replace("\\", "/");
                await Task.Run(() => scp.Upload(ms, scpDest));
                scp.Disconnect();
                uploaded = true;
            }
            catch
            {
                // Fallback a SFTP
            }

            if (!uploaded)
            {
                using var sftp = new SftpClient(connectionInfo);
                await Task.Run(() => sftp.Connect());
                using var ms = new MemoryStream(bytes);
                string sftpPath = remoteWinPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase)
                    ? "/" + remoteWinPath.Replace("\\", "/")
                    : remoteWinPath.Replace("\\", "/");
                await Task.Run(() => sftp.UploadFile(ms, sftpPath, true));
                sftp.Disconnect();
            }
        }
    }
}
