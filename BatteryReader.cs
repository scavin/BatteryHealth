using System;
using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BatteryHealth;

public enum BatteryPowerState
{
    Unknown,
    Charging,
    Discharging,
    PluggedIn
}

internal sealed class BatterySnapshot
{
    public string? Name { get; }
    public string? Manufacturer { get; }
    public uint? DesignedCapacity { get; }
    public uint? FullChargedCapacity { get; }
    public uint? CycleCount { get; }
    public int? ChargePercent { get; }
    public BatteryPowerState PowerState { get; }
    public double? ChargePowerWatts { get; }
    public bool IsRelativeCapacity { get; }

    public BatterySnapshot(string? name, string? manufacturer, uint? designedCapacity,
        uint? fullChargedCapacity, uint? cycleCount, int? chargePercent, BatteryPowerState powerState,
        double? chargePowerWatts = null, bool isRelativeCapacity = false)
    {
        Name = name;
        Manufacturer = manufacturer;
        DesignedCapacity = designedCapacity;
        FullChargedCapacity = fullChargedCapacity;
        CycleCount = cycleCount;
        ChargePercent = chargePercent;
        PowerState = powerState;
        ChargePowerWatts = chargePowerWatts;
        IsRelativeCapacity = isRelativeCapacity;
    }

    public double? HealthPercent => DesignedCapacity > 0 && FullChargedCapacity.HasValue
        ? Math.Min(100, FullChargedCapacity.Value * 100.0 / DesignedCapacity.Value)
        : (double?)null;

    public int? RoundedHealthPercent => HealthPercent is double health
        ? (int)Math.Round(health, MidpointRounding.AwayFromZero)
        : null;

    public uint? WearCapacity => DesignedCapacity is uint design && FullChargedCapacity is uint full
        ? design > full ? design - full : 0
        : null;
}

internal static class BatteryReader
{
    private static readonly Guid BatteryClassGuid = new("72631E54-78A4-11D0-BCF7-00AA00B7B32A");
    private const uint DigcfPresent = 0x2;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint IoctlQueryTag = 0x00294040;
    private const uint IoctlQueryInformation = 0x00294044;
    private const uint IoctlQueryStatus = 0x0029404C;

    private const uint BatteryCapacityRelative = 0x40000000;
    private const uint BatteryUnknownCapacity = uint.MaxValue;
    private const uint BatteryUnknownVoltage = uint.MaxValue;
    private const int BatteryUnknownRate = int.MinValue;
    private const uint BatteryPowerOnLine = 0x1;
    private const uint BatteryDischarging = 0x2;
    private const uint BatteryCharging = 0x4;

    private const int ErrorFileNotFound = 2;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorNoSuchDevice = 433;
    private const int ErrorDeviceNotConnected = 1167;

    public static BatterySnapshot? Read()
    {
        Exception? nativeError = null;
        try
        {
            var native = ReadNative();
            if (native is not null) return native;
        }
        catch (Exception ex)
        {
            // Some OEM battery drivers expose data to WMI but reject direct IOCTL queries.
            nativeError = ex;
        }

        try
        {
            var wmi = ReadWmi();
            if (wmi is not null) return wmi;
        }
        catch (Exception wmiEx)
        {
            throw nativeError ?? wmiEx;
        }

        if (nativeError is not null)
            throw nativeError;

        return null;
    }

    private static BatterySnapshot? ReadNative()
    {
        var batteryClassGuid = BatteryClassGuid;
        var set = SetupDiGetClassDevs(ref batteryClassGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());

        Exception? lastError = null;
        var detailHeaderSize = IntPtr.Size == 8 ? 8 : 6;

        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref batteryClassGuid, index, ref data))
                {
                    var enumError = Marshal.GetLastWin32Error();
                    if (enumError != ErrorNoMoreItems)
                        lastError ??= new Win32Exception(enumError);
                    break;
                }

                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed < (uint)detailHeaderSize)
                {
                    var sizeError = Marshal.GetLastWin32Error();
                    if (sizeError != 0) lastError ??= new Win32Exception(sizeError);
                    continue;
                }

                var detail = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(detail, detailHeaderSize);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, needed, out _, IntPtr.Zero))
                    {
                        lastError ??= new Win32Exception(Marshal.GetLastWin32Error());
                        continue;
                    }

                    var path = Marshal.PtrToStringUni(detail + 4)?.Trim() ?? string.Empty;
                    if (path.Length == 0) continue;

                    using var handle = OpenBattery(path, out var openError);
                    if (handle.IsInvalid)
                    {
                        if (openError != 0) lastError ??= new Win32Exception(openError);
                        continue;
                    }

                    try
                    {
                        var snapshot = ReadFromHandle(handle);
                        if (snapshot is not null) return snapshot;
                    }
                    catch (Win32Exception ex)
                    {
                        lastError ??= ex;
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        if (lastError is not null) throw lastError;
        return null;
    }

    private static SafeFileHandle OpenBattery(string path, out int lastWin32Error)
    {
        var handle = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            lastWin32Error = 0;
            return handle;
        }

        handle.Dispose();
        var readOnlyHandle = CreateFile(path, GenericRead, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        lastWin32Error = readOnlyHandle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return readOnlyHandle;
    }

    private static BatterySnapshot? ReadWmi()
    {
        using var battery = QueryFirst(@"root\cimv2",
            "SELECT Name, Status, EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery",
            throwOnError: true);
        if (battery is null) return null;

        var name = ReadString(battery, "Name");
        var charge = ToChargePercent(ReadObject(battery, "EstimatedChargeRemaining"));
        var win32BatteryStatus = ToInt(ReadObject(battery, "BatteryStatus"));

        using var staticData = QueryFirst(@"root\wmi", "SELECT * FROM BatteryStaticData");
        var instanceName = ReadString(staticData, "InstanceName");
        var capabilities = ToRawUInt(ReadObject(staticData, "Capabilities")) ?? 0;
        var isRelative = (capabilities & BatteryCapacityRelative) != 0;
        var designed = ToValidCapacity(ReadObject(staticData, "DesignedCapacity"));
        name = ReadString(staticData, "DeviceName") ?? name;
        var manufacturer = ReadString(staticData, "ManufactureName");

        using var fullData = QueryFirst(@"root\wmi", "SELECT * FROM BatteryFullChargedCapacity", instanceName);
        var full = ToValidCapacity(ReadObject(fullData, "FullChargedCapacity"));

        using var cycleData = QueryFirst(@"root\wmi", "SELECT * FROM BatteryCycleCount", instanceName);
        var cycles = ToValidCycleCount(ReadObject(cycleData, "CycleCount"));

        using var statusData = QueryFirst(@"root\wmi", "SELECT * FROM BatteryStatus", instanceName);
        if (charge is null &&
            ToValidCapacity(ReadObject(statusData, "RemainingCapacity")) is uint remaining &&
            full is uint fullCap)
        {
            charge = (int)Math.Max(0, Math.Min(100, Math.Round(remaining * 100.0 / fullCap, MidpointRounding.AwayFromZero)));
        }

        double? chargePower = null;
        if (ToValidPositiveRate(ReadObject(statusData, "ChargeRate")) is int positiveRate)
        {
            if (!isRelative)
            {
                chargePower = positiveRate / 1000.0;
            }
            else if (ToValidVoltage(ReadObject(statusData, "Voltage")) is uint voltage)
            {
                chargePower = positiveRate * (double)voltage / 1_000_000.0;
            }
        }

        var powerState = statusData is not null
            ? WmiRealtimePowerState(statusData, win32BatteryStatus)
            : WmiPowerState(win32BatteryStatus);

        return new BatterySnapshot(name, manufacturer, designed, full, cycles, charge, powerState, chargePower, isRelative);
    }

    private static ManagementObject? QueryFirst(string scope, string query, string? instanceName = null, bool throwOnError = false)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var collection = searcher.Get();
            ManagementObject? fallback = null;

            foreach (ManagementBaseObject baseObj in collection)
            {
                if (baseObj is not ManagementObject item) continue;

                if (instanceName is not null &&
                    string.Equals(ReadString(item, "InstanceName"), instanceName, StringComparison.OrdinalIgnoreCase))
                {
                    fallback?.Dispose();
                    return item;
                }

                if (fallback is null)
                {
                    fallback = item;
                }
                else
                {
                    item.Dispose();
                }
            }

            return fallback;
        }
        catch (ManagementException) when (!throwOnError)
        {
            return null;
        }
    }

    private static object? ReadObject(ManagementBaseObject? obj, string propertyName)
    {
        if (obj is null) return null;
        try { return obj[propertyName]; }
        catch (ManagementException) { return null; }
    }

    private static string? ReadString(ManagementBaseObject? obj, string propertyName)
    {
        var raw = ReadObject(obj, propertyName);
        if (raw is null) return null;
        var text = (raw as string ?? Convert.ToString(raw))?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static bool? ReadBool(ManagementBaseObject? obj, string propertyName)
    {
        var raw = ReadObject(obj, propertyName);
        if (raw is null) return null;
        try { return Convert.ToBoolean(raw); }
        catch (Exception) { return null; }
    }

    private static uint? ToRawUInt(object? value)
    {
        if (value is null) return null;
        try { return Convert.ToUInt32(value); }
        catch (Exception) { return null; }
    }

    private static uint? ToValidCapacity(object? value) =>
        ToRawUInt(value) is uint converted ? ValidCapacity(converted) : null;

    private static uint? ToValidCycleCount(object? value) =>
        ToRawUInt(value) is uint converted && converted != uint.MaxValue ? converted : null;

    private static uint? ToValidVoltage(object? value) =>
        ToRawUInt(value) is uint converted && converted > 0 && converted != BatteryUnknownVoltage ? converted : null;

    private static int? ToValidPositiveRate(object? value)
    {
        if (value is null) return null;
        try
        {
            var converted = Convert.ToInt64(value);
            // Reject negative values and unknown-rate sentinels (0x80000000 signed/unsigned, uint.MaxValue).
            if (converted < 0 || converted >= int.MaxValue) return null;
            return (int)converted;
        }
        catch (Exception) { return null; }
    }

    private static int? ToInt(object? value)
    {
        if (value is null) return null;
        try { return Convert.ToInt32(value); }
        catch (Exception) { return null; }
    }

    private static int? ToChargePercent(object? value) =>
        ToInt(value) is int pct && pct >= 0 && pct <= 100 ? pct : null;

    private static BatteryPowerState WmiRealtimePowerState(ManagementObject statusData, int? fallbackWin32Status)
    {
        if (ReadBool(statusData, "Charging") == true) return BatteryPowerState.Charging;
        if (ReadBool(statusData, "Discharging") == true) return BatteryPowerState.Discharging;
        if (ReadBool(statusData, "PowerOnline") == true) return BatteryPowerState.PluggedIn;
        return WmiPowerState(fallbackWin32Status);
    }

    private static BatteryPowerState WmiPowerState(int? status) => status switch
    {
        1 => BatteryPowerState.Discharging,
        2 or 3 or 11 => BatteryPowerState.PluggedIn,
        >= 6 and <= 9 => BatteryPowerState.Charging,
        _ => BatteryPowerState.Unknown
    };

    private static BatterySnapshot? ReadFromHandle(SafeFileHandle handle)
    {
        uint wait = 0;
        if (!DeviceIoControl(handle, IoctlQueryTag, ref wait, sizeof(uint), out uint tag, sizeof(uint), out _, IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            if (err is ErrorFileNotFound or ErrorNoSuchDevice or ErrorDeviceNotConnected)
                return null;
            throw new Win32Exception(err);
        }

        if (tag == 0) return null;

        var query = new BATTERY_QUERY_INFORMATION { BatteryTag = tag, InformationLevel = BatteryQueryInformationLevel.BatteryInformation };
        if (!DeviceIoControl(handle, IoctlQueryInformation, ref query, Marshal.SizeOf<BATTERY_QUERY_INFORMATION>(),
            out BATTERY_INFORMATION info, Marshal.SizeOf<BATTERY_INFORMATION>(), out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var name = QueryString(handle, tag, BatteryQueryInformationLevel.BatteryDeviceName);
        var manufacturer = QueryString(handle, tag, BatteryQueryInformationLevel.BatteryManufactureName);

        var waitStatus = new BATTERY_WAIT_STATUS { BatteryTag = tag };
        BATTERY_STATUS? status = null;
        if (DeviceIoControl(handle, IoctlQueryStatus, ref waitStatus, Marshal.SizeOf<BATTERY_WAIT_STATUS>(),
            out BATTERY_STATUS batteryStatus, Marshal.SizeOf<BATTERY_STATUS>(), out _, IntPtr.Zero))
            status = batteryStatus;

        var isRelative = (info.Capabilities & BatteryCapacityRelative) != 0;
        var designedCapacity = ValidCapacity(info.DesignedCapacity);
        var fullChargedCapacity = ValidCapacity(info.FullChargedCapacity);
        var currentCapacity = status is { Capacity: var cap } ? ValidCapacity(cap) : null;

        var charge = currentCapacity is uint current && fullChargedCapacity is uint full
            ? (int)Math.Max(0, Math.Min(100, Math.Round(current * 100.0 / full, MidpointRounding.AwayFromZero)))
            : (int?)null;

        var state = status?.PowerState switch
        {
            uint s when (s & BatteryCharging) != 0 => BatteryPowerState.Charging,
            uint s when (s & BatteryDischarging) != 0 => BatteryPowerState.Discharging,
            uint s when (s & BatteryPowerOnLine) != 0 => BatteryPowerState.PluggedIn,
            _ => BatteryPowerState.Unknown
        };

        // Relative rates have no watt unit. BATTERY_UNKNOWN_RATE is signed LONG_MIN (0x80000000).
        // If relative unit is used and voltage is known, calculate power from mA * mV.
        double? chargePower = null;
        if (status is { Rate: var rate } && rate != BatteryUnknownRate)
        {
            var positiveRate = Math.Max(0, rate);
            if (!isRelative)
            {
                chargePower = positiveRate / 1000.0;
            }
            else if (status.Value.Voltage is var voltage && voltage != BatteryUnknownVoltage && voltage > 0)
            {
                chargePower = positiveRate * (double)voltage / 1_000_000.0;
            }
        }

        return new BatterySnapshot(name, manufacturer,
            designedCapacity, fullChargedCapacity,
            info.CycleCount == uint.MaxValue ? null : info.CycleCount,
            charge, state, chargePower, isRelative);
    }

    private static uint? ValidCapacity(uint value) => value is 0 or BatteryUnknownCapacity ? null : value;

    private static string? QueryString(SafeFileHandle handle, uint tag, BatteryQueryInformationLevel level)
    {
        var query = new BATTERY_QUERY_INFORMATION { BatteryTag = tag, InformationLevel = level };
        const int bufferBytes = 512;
        var buffer = Marshal.AllocHGlobal(bufferBytes);
        try
        {
            if (!DeviceIoControl(handle, IoctlQueryInformation, ref query, Marshal.SizeOf<BATTERY_QUERY_INFORMATION>(),
                buffer, bufferBytes, out uint returned, IntPtr.Zero) || returned < sizeof(char))
                return null;

            var charCount = Math.Min((int)(returned / sizeof(char)), bufferBytes / sizeof(char));
            var raw = Marshal.PtrToStringUni(buffer, charCount) ?? string.Empty;
            var nullIndex = raw.IndexOf('\0');
            if (nullIndex >= 0) raw = raw.Substring(0, nullIndex);
            var text = raw.Trim();
            return text.Length == 0 ? null : text;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private enum BatteryQueryInformationLevel { BatteryInformation, BatteryGranularityInformation, BatteryTemperature, BatteryEstimatedTime, BatteryDeviceName, BatteryManufactureDate, BatteryManufactureName }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_QUERY_INFORMATION { public uint BatteryTag; public BatteryQueryInformationLevel InformationLevel; public int AtRate; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BATTERY_INFORMATION
    {
        public uint Capabilities;
        public byte Technology;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public byte[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public byte[] Chemistry;
        public uint DesignedCapacity;
        public uint FullChargedCapacity;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_WAIT_STATUS { public uint BatteryTag; public uint Timeout; public uint PowerState; public uint LowCapacity; public uint HighCapacity; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_STATUS { public uint PowerState; public uint Capacity; public uint Voltage; public int Rate; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, uint index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint needed, IntPtr deviceInfo);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref uint input, int inputSize, out uint output, int outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref BATTERY_QUERY_INFORMATION input, int inputSize, out BATTERY_INFORMATION output, int outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref BATTERY_QUERY_INFORMATION input, int inputSize, IntPtr output, int outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref BATTERY_WAIT_STATUS input, int inputSize, out BATTERY_STATUS output, int outputSize, out uint returned, IntPtr overlapped);
}
