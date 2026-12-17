using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MaisterPatch.UI;

// ======================================================================
//  Contadores de desempenho do Windows (PDH), sem pacotes extras
// ======================================================================
internal sealed class PdhQuery : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Explicit)]
    private struct PdhValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double Valor;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? fonte, IntPtr dados, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string caminho, IntPtr dados, out IntPtr contador);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr contador, uint formato, out uint tipo, out PdhValue valor);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr contador, uint formato, ref uint tamanho, out uint quantidade, IntPtr buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    private IntPtr query;

    public PdhQuery()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) throw new InvalidOperationException("PDH indisponível");
    }

    public IntPtr Add(string caminho)
        => PdhAddEnglishCounterW(query, caminho, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;

    public void Collect() => PdhCollectQueryData(query);

    public double? Value(IntPtr contador)
    {
        uint r = PdhGetFormattedCounterValue(contador, PDH_FMT_DOUBLE, out _, out var v);
        if (r != 0 || (v.CStatus != 0 && v.CStatus != 1)) return null;
        return v.Valor;
    }

    // Contadores com curinga (*): retorna uma lista (instância, valor)
    public List<(string Nome, double Valor)>? Array(IntPtr contador)
    {
        uint tamanho = 0, qtd = 0;
        uint r = PdhGetFormattedCounterArrayW(contador, PDH_FMT_DOUBLE, ref tamanho, out qtd, IntPtr.Zero);
        if (r != PDH_MORE_DATA || tamanho == 0) return null;

        IntPtr buf = Marshal.AllocHGlobal((int)tamanho);
        try
        {
            r = PdhGetFormattedCounterArrayW(contador, PDH_FMT_DOUBLE, ref tamanho, out qtd, buf);
            if (r != 0) return null;

            const int offStatus = 8, offValor = 16, tamItem = 24;   // layout x64 de PDH_FMT_COUNTERVALUE_ITEM_W
            var lista = new List<(string Nome, double Valor)>();
            for (int i = 0; i < qtd; i++)
            {
                IntPtr p = IntPtr.Add(buf, i * tamItem);
                string nome = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p)) ?? "";
                uint status = (uint)Marshal.ReadInt32(p, offStatus);
                if (status != 0 && status != 1) continue;
                double valor = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p, offValor));
                lista.Add((nome, valor));
            }
            return lista;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Dispose()
    {
        if (query != IntPtr.Zero) { PdhCloseQuery(query); query = IntPtr.Zero; }
    }
}

// ======================================================================
//  Leitura de CPU, RAM, disco, rede e vídeo para a guia Monitoramento
// ======================================================================
internal sealed class SysMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemStatus
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemStatus s);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long kb);
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    private static ulong Ul(FILETIME ft) => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    // ---- valores atuais ----
    public int CpuPct, RamPct;
    public int DiscoPct = -1, GpuPct = -1;
    public double RamUsadaGb, RamTotalGb, RamInstaladaGb;
    public double NetDown, NetUp, NetMbps;
    public string NetNome = "Sem conexão";
    public string GpuNome = "Não identificada";
    public double VramGb;

    private ulong pIdle, pKernel, pUser;
    private bool cpuInit;
    private long pRx, pTx, pTick;
    private string netId = "";
    private bool netInit;

    private PdhQuery? pdh;
    private IntPtr cDisco, cGpu;
    private bool pdhTentado;

    public SysMonitor()
    {
        try
        {
            if (GetPhysicallyInstalledSystemMemory(out long kb) && kb > 0) RamInstaladaGb = kb / 1024.0 / 1024.0;
        }
        catch { }
        LerGpu();
    }

    private void LerGpu()
    {
        try
        {
            using (var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (cls == null) return;
                string melhorNome = "";
                double melhorVram = -1;
                foreach (var sub in cls.GetSubKeyNames())
                {
                    if (sub.Length != 4 || !char.IsDigit(sub[0])) continue;
                    using (var k = cls.OpenSubKey(sub))
                    {
                        string nome = k?.GetValue("DriverDesc")?.ToString() ?? "";
                        if (nome == "" || nome.Contains("Basic", StringComparison.OrdinalIgnoreCase) || nome.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                        double vram = 0;
                        object? v = k?.GetValue("HardwareInformation.qwMemorySize");
                        if (v == null) v = k?.GetValue("HardwareInformation.MemorySize");
                        if (v is long l) vram = l / 1024.0 / 1024 / 1024;
                        else if (v is int i) vram = (uint)i / 1024.0 / 1024 / 1024;
                        else if (v is byte[] b && b.Length >= 8) vram = BitConverter.ToUInt64(b, 0) / 1024.0 / 1024 / 1024;
                        else if (v is byte[] b4 && b4.Length >= 4) vram = BitConverter.ToUInt32(b4, 0) / 1024.0 / 1024 / 1024;
                        if (vram > melhorVram) { melhorVram = vram; melhorNome = nome; }
                    }
                }
                if (melhorNome != "") { GpuNome = melhorNome; VramGb = Math.Max(0, melhorVram); }
            }
        }
        catch { }
    }

    private void IniciarPdh()
    {
        if (pdhTentado) return;
        pdhTentado = true;
        try
        {
            pdh = new PdhQuery();
            cDisco = pdh.Add(@"\PhysicalDisk(_Total)\% Disk Time");
            cGpu = pdh.Add(@"\GPU Engine(*)\Utilization Percentage");
            pdh.Collect();
        }
        catch { pdh = null; }
    }

    public void Sample()
    {
        SampleRam();
        SampleCpu();
        SampleRede();

        IniciarPdh();
        if (pdh == null) return;
        try
        {
            pdh.Collect();
            if (cDisco != IntPtr.Zero)
            {
                var v = pdh.Value(cDisco);
                DiscoPct = v.HasValue ? (int)Math.Clamp(Math.Round(v.Value), 0, 100) : -1;
            }
            GpuPct = cGpu != IntPtr.Zero ? CalcGpu() : -1;
        }
        catch { }
    }

    private int CalcGpu()
    {
        var itens = pdh!.Array(cGpu);
        if (itens == null) return -1;
        var soma = new Dictionary<string, double>();
        foreach (var (nome, valor) in itens)
        {
            int l = nome.IndexOf("luid_", StringComparison.Ordinal);
            int p = nome.IndexOf("_phys_", StringComparison.Ordinal);
            string luid = (l >= 0 && p > l) ? nome.Substring(l, p - l) : "";
            int e = nome.IndexOf("engtype_", StringComparison.Ordinal);
            string eng = e >= 0 ? nome.Substring(e) : "";
            string chave = luid + "|" + eng;
            soma[chave] = soma.TryGetValue(chave, out var acc) ? acc + valor : valor;
        }
        return soma.Count == 0 ? 0 : (int)Math.Clamp(Math.Round(soma.Values.Max()), 0, 100);
    }

    private void SampleRam()
    {
        try
        {
            var ms = new MemStatus { dwLength = (uint)Marshal.SizeOf<MemStatus>() };
            if (!GlobalMemoryStatusEx(ref ms)) return;
            RamTotalGb = ms.ullTotalPhys / 1024.0 / 1024 / 1024;
            RamUsadaGb = (ms.ullTotalPhys - ms.ullAvailPhys) / 1024.0 / 1024 / 1024;
            RamPct = (int)Math.Clamp(ms.dwMemoryLoad, 0, 100);
        }
        catch { }
    }

    private void SampleCpu()
    {
        try
        {
            if (!GetSystemTimes(out var i, out var k, out var u)) return;
            ulong idle = Ul(i), kernel = Ul(k), user = Ul(u);
            if (cpuInit)
            {
                ulong di = idle > pIdle ? idle - pIdle : 0;
                ulong dk = kernel > pKernel ? kernel - pKernel : 0;
                ulong du = user > pUser ? user - pUser : 0;
                ulong total = dk + du;
                CpuPct = total > 0 ? (int)Math.Clamp(Math.Round((1.0 - (double)di / total) * 100.0), 0, 100) : 0;
            }
            pIdle = idle; pKernel = kernel; pUser = user; cpuInit = true;
        }
        catch { }
    }

    private static bool TemGateway(NetworkInterface n)
    {
        try { return n.GetIPProperties().GatewayAddresses.Count > 0; } catch { return false; }
    }

    private void SampleRede()
    {
        try
        {
            var ativas = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .ToList();
            var principal = ativas.Where(TemGateway).OrderByDescending(n => n.Speed).FirstOrDefault()
                            ?? ativas.OrderByDescending(n => n.Speed).FirstOrDefault();
            if (principal == null)
            {
                NetDown = NetUp = 0; NetNome = "Sem conexão"; NetMbps = 0; netInit = false;
                return;
            }

            var st = principal.GetIPv4Statistics();
            long rx = st.BytesReceived, tx = st.BytesSent, agora = Stopwatch.GetTimestamp();
            if (netInit && principal.Id == netId)
            {
                double dt = (agora - pTick) / (double)Stopwatch.Frequency;
                if (dt > 0)
                {
                    long dr = rx - pRx; if (dr < 0) dr += 1L << 32;   // contador de 32 bits pode dar a volta
                    long dtx = tx - pTx; if (dtx < 0) dtx += 1L << 32;
                    NetDown = dr / dt;
                    NetUp = dtx / dt;
                }
            }
            pRx = rx; pTx = tx; pTick = agora; netId = principal.Id; netInit = true;
            NetNome = principal.Name;
            NetMbps = principal.Speed > 0 ? principal.Speed / 1e6 : 0;
        }
        catch { }
    }

    public void Dispose()
    {
        pdh?.Dispose();
        pdh = null;
    }
}

// ======================================================================
//  Identifica se a unidade é SSD, HDD ou NVMe consultando o driver de
//  armazenamento do Windows (mesma informação usada pela desfragmentação).
// ======================================================================
internal static class DiscoInfo
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string nome, uint acesso, uint compart, IntPtr seg, uint disp, uint flags, IntPtr modelo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint codigo, byte[] entrada, int tamEntrada, byte[] saida, int tamSaida, out int retornados, IntPtr sobreposto);

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int BusUsb = 7, BusNvme = 17;

    private static string Texto(byte[] buf, int off)
    {
        if (off <= 0 || off >= buf.Length) return "";
        int fim = off;
        while (fim < buf.Length && buf[fim] != 0) fim++;
        return Encoding.ASCII.GetString(buf, off, fim - off).Trim();
    }

    /// <summary>Retorna ("NVMe" | "SSD" | "HDD" | "", modelo). Tipo vazio = não foi possível identificar.</summary>
    public static (string Tipo, string Modelo) Detectar(string letra)
    {
        try
        {
            using (var h = CreateFileW(@"\\.\" + letra + ":", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return ("", "");

                // 1) Descritor do dispositivo: barramento (NVMe, SATA, USB...) e modelo
                int bus = -1;
                string modelo = "";
                var consulta = new byte[12];                       // PropertyId = 0 (StorageDeviceProperty), QueryType = 0
                var saida = new byte[1024];
                if (DeviceIoControl(h, IoctlStorageQueryProperty, consulta, consulta.Length, saida, saida.Length, out int ret, IntPtr.Zero) && ret >= 36)
                {
                    bus = BitConverter.ToInt32(saida, 28);
                    string fabricante = Texto(saida, BitConverter.ToInt32(saida, 12));
                    string produto = Texto(saida, BitConverter.ToInt32(saida, 16));
                    if (fabricante.Equals("NVMe", StringComparison.OrdinalIgnoreCase) ||
                        fabricante.Equals("ATA", StringComparison.OrdinalIgnoreCase) ||
                        fabricante.Equals("SCSI", StringComparison.OrdinalIgnoreCase)) fabricante = "";
                    modelo = (fabricante + " " + produto).Trim();
                }

                // 2) Penalidade de busca: true = disco mecânico (HDD), false = estado sólido (SSD)
                bool? hdd = null;
                var consulta2 = new byte[12];
                BitConverter.GetBytes(7).CopyTo(consulta2, 0);     // PropertyId = 7 (StorageDeviceSeekPenaltyProperty)
                var saida2 = new byte[16];
                if (DeviceIoControl(h, IoctlStorageQueryProperty, consulta2, consulta2.Length, saida2, saida2.Length, out int ret2, IntPtr.Zero) && ret2 >= 9)
                    hdd = saida2[8] != 0;

                string tipo;
                if (bus == BusNvme) tipo = "NVMe";
                else if (hdd == false) tipo = "SSD";
                else if (hdd == true) tipo = "HDD";
                else tipo = "";

                if (tipo != "" && bus == BusUsb) tipo += " (USB)";
                return (tipo, modelo);
            }
        }
        catch { return ("", ""); }
    }
}
