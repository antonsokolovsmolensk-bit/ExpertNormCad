using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Read-only discovery of Windows Portable Devices (MTP/WPD).
/// Does not open a device session or read/copy any content.
/// </summary>
public static class WindowsPortableDeviceDiscovery
{
    private static readonly Guid PortableDeviceManagerClassId = new("0AF10CEC-2ECD-4B92-9581-34F6AE0637F3");

    public static IReadOnlyList<PortableDeviceDescriptor> Enumerate(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        object? managerObject = null;
        IPortableDeviceManager? manager = null;
        try
        {
            var managerType = Type.GetTypeFromCLSID(PortableDeviceManagerClassId, throwOnError: true)
                ?? throw new InvalidOperationException("Windows Portable Devices Manager недоступен.");
            managerObject = Activator.CreateInstance(managerType)
                ?? throw new InvalidOperationException("Не удалось создать Windows Portable Devices Manager.");
            manager = (IPortableDeviceManager)managerObject;
            Marshal.ThrowExceptionForHR(manager.RefreshDeviceList());

            uint count = 0;
            Marshal.ThrowExceptionForHR(manager.GetDevices(IntPtr.Zero, ref count));
            if (count == 0)
                return Array.Empty<PortableDeviceDescriptor>();
            if (count > 1024)
                throw new InvalidOperationException("Windows вернула неправдоподобное количество MTP-устройств.");

            IntPtr deviceIdArray = Marshal.AllocCoTaskMem(checked((int)count * IntPtr.Size));
            var allocatedStrings = new List<IntPtr>();
            try
            {
                for (int i = 0; i < count; i++)
                    Marshal.WriteIntPtr(deviceIdArray, i * IntPtr.Size, IntPtr.Zero);

                uint returned = count;
                Marshal.ThrowExceptionForHR(manager.GetDevices(deviceIdArray, ref returned));
                if (returned > count)
                    throw new InvalidOperationException("Windows вернула некорректное количество идентификаторов устройств.");

                var result = new List<PortableDeviceDescriptor>(checked((int)returned));
                for (int i = 0; i < returned; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IntPtr idPointer = Marshal.ReadIntPtr(deviceIdArray, i * IntPtr.Size);
                    if (idPointer == IntPtr.Zero)
                        continue;
                    allocatedStrings.Add(idPointer);
                    string deviceId = Marshal.PtrToStringUni(idPointer) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(deviceId))
                        continue;

                    string friendlyName = ReadDeviceString(manager, deviceId, DeviceStringKind.FriendlyName);
                    string manufacturer = ReadDeviceString(manager, deviceId, DeviceStringKind.Manufacturer);
                    string description = ReadDeviceString(manager, deviceId, DeviceStringKind.Description);
                    result.Add(new PortableDeviceDescriptor(deviceId, friendlyName, manufacturer, description));
                }
                return result;
            }
            finally
            {
                foreach (IntPtr pointer in allocatedStrings)
                    Marshal.FreeCoTaskMem(pointer);
                Marshal.FreeCoTaskMem(deviceIdArray);
            }
        }
        finally
        {
            if (manager != null && Marshal.IsComObject(manager))
                Marshal.ReleaseComObject(manager);
            if (managerObject != null && Marshal.IsComObject(managerObject) &&
                !ReferenceEquals(managerObject, manager))
                Marshal.ReleaseComObject(managerObject);
        }
    }

    private static string ReadDeviceString(IPortableDeviceManager manager, string deviceId, DeviceStringKind kind)
    {
        uint length = 0;
        int hr = InvokeStringMethod(manager, deviceId, IntPtr.Zero, ref length, kind);
        if (hr < 0 || length == 0 || length > 32768)
            return string.Empty;

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
        try
        {
            for (int i = 0; i < length; i++)
                Marshal.WriteInt16(buffer, i * sizeof(char), 0);
            hr = InvokeStringMethod(manager, deviceId, buffer, ref length, kind);
            if (hr < 0)
                return string.Empty;
            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int InvokeStringMethod(IPortableDeviceManager manager, string deviceId, IntPtr buffer,
        ref uint length, DeviceStringKind kind) => kind switch
    {
        DeviceStringKind.FriendlyName => manager.GetDeviceFriendlyName(deviceId, buffer, ref length),
        DeviceStringKind.Manufacturer => manager.GetDeviceManufacturer(deviceId, buffer, ref length),
        _ => manager.GetDeviceDescription(deviceId, buffer, ref length)
    };

    private enum DeviceStringKind { FriendlyName, Manufacturer, Description }

    [ComImport]
    [Guid("A1567595-4C2F-4574-A6FA-ECEF917B9A40")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPortableDeviceManager
    {
        [PreserveSig] int GetDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
        [PreserveSig] int RefreshDeviceList();
        [PreserveSig] int GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string pnpDeviceId,
            IntPtr friendlyName, ref uint characterCount);
        [PreserveSig] int GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string pnpDeviceId,
            IntPtr description, ref uint characterCount);
        [PreserveSig] int GetDeviceManufacturer([MarshalAs(UnmanagedType.LPWStr)] string pnpDeviceId,
            IntPtr manufacturer, ref uint characterCount);
        [PreserveSig] int GetDeviceProperty([MarshalAs(UnmanagedType.LPWStr)] string pnpDeviceId,
            [MarshalAs(UnmanagedType.LPWStr)] string propertyName, IntPtr propertyValue,
            ref uint byteCount, ref uint propertyType);
        [PreserveSig] int GetPrivateDevices(IntPtr pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
    }
}

public sealed class PortableDeviceDescriptor
{
    internal PortableDeviceDescriptor(string deviceId, string friendlyName, string manufacturer, string description)
    {
        DeviceId = deviceId;
        FriendlyName = friendlyName;
        Manufacturer = manufacturer;
        Description = description;
    }

    internal string DeviceId { get; }
    public string FriendlyName { get; }
    public string Manufacturer { get; }
    public string Description { get; }

    public override string ToString()
    {
        string name = string.IsNullOrWhiteSpace(FriendlyName) ? "MTP-устройство без имени" : FriendlyName;
        string maker = string.IsNullOrWhiteSpace(Manufacturer) ? string.Empty : " — " + Manufacturer;
        string description = string.IsNullOrWhiteSpace(Description) ? string.Empty : Environment.NewLine + Description;
        return name + maker + description;
    }
}
