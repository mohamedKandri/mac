// Throwaway proof of concept: can this PC read the paired iPhone's notifications through Apple's ANCS
// (Apple Notification Center Service, Bluetooth LE GATT)? Prints what happens to the console and ancs-log.txt.
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

var ancs = new Guid("7905F431-B5CE-4E99-A40F-4B1E122D00D0");
var notificationSource = new Guid("9FBF120D-6301-42D9-8C58-25E699A21DBD");
var controlPoint = new Guid("69D1D8F3-45E1-49A8-9821-9BBDFDAAD9D9");
var dataSource = new Guid("22EAC6E9-24D6-4BB5-BE44-B36ACE7C7BFB");
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 90;
var log = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "ancs-log.txt")) { AutoFlush = true };
void Log(string line) { var t = $"{DateTime.Now:HH:mm:ss} {line}"; Console.WriteLine(t); log.WriteLine(t); }

var devices = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
Log($"paired LE devices: {string.Join(", ", devices.Select(d => d.Name))}");
// The iPhone's LE side may carry another name ("4" here): prefer "iPhone", else any paired LE device.
var info = devices.FirstOrDefault(d => d.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) ?? devices.FirstOrDefault();
if (info is null) { Log("no paired LE device"); return; }
Log($"using: '{info.Name}' {info.Id}");

using var phone = await BluetoothLEDevice.FromIdAsync(info.Id);
if (phone is null) { Log("FromIdAsync returned null (access denied?)"); return; }
Log($"device: {phone.Name} status={phone.ConnectionStatus} protection={phone.DeviceInformation.Pairing.ProtectionLevel}");

// ANCS: the accessory advertises a *service solicitation* for ANCS, and the iPhone connects to it. AD type 0x15 =
// "list of 128-bit service solicitation UUIDs", UUID in little-endian byte order.
var publisher = new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementPublisher();
var solicitation = new DataWriter();
solicitation.WriteBytes(ancs.ToByteArray().Take(4).Reverse().Concat(ancs.ToByteArray().Skip(4).Take(2).Reverse())
    .Concat(ancs.ToByteArray().Skip(6).Take(2).Reverse()).Concat(ancs.ToByteArray().Skip(8)).Reverse().ToArray());
publisher.Advertisement.DataSections.Add(new Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementDataSection(0x15, solicitation.DetachBuffer()));
publisher.StatusChanged += (_, e) => Log($"advertising: {e.Status} {e.Error}");
try { publisher.Start(); } catch (Exception ex) { Log($"advertising failed: {ex.Message}"); }

// A connectable advertisement too: the publisher above is non-connectable by default, and the iPhone only connects
// to an accessory that accepts connections. A small GATT service of our own is what Windows advertises connectably.
var own = await GattServiceProvider.CreateAsync(new Guid("5C1C6A1E-2D5B-4E5E-9C3A-1F0E2D3C4B5A"));
if (own.Error == BluetoothError.Success)
{
    own.ServiceProvider.AdvertisementStatusChanged += (_, e) => Log($"connectable advertising: {e.Status} {e.Error}");
    own.ServiceProvider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
}
else Log($"GATT service provider: {own.Error}");

var connected = new TaskCompletionSource();
phone.ConnectionStatusChanged += (d, _) =>
{
    Log($"connection: {d.ConnectionStatus}");
    if (d.ConnectionStatus == BluetoothConnectionStatus.Connected) connected.TrySetResult();
};
if (phone.ConnectionStatus == BluetoothConnectionStatus.Connected) connected.TrySetResult();
Log("waiting for the iPhone to connect (up to 240 s)...");
if (await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(240))) != connected.Task) { Log("the iPhone never connected"); return; }

// Ask Windows to keep the LE link open while we listen (otherwise it may drop an idle connection).
var session = await GattSession.FromDeviceIdAsync(phone.BluetoothDeviceId);
session.MaintainConnection = true;
session.SessionStatusChanged += (_, e) => Log($"session: {e.Status} {e.Error}");
Log($"session: {session.SessionStatus} maintain={session.MaintainConnection}");

GattDeviceServicesResult services = await phone.GetGattServicesForUuidAsync(ancs, BluetoothCacheMode.Uncached);
Log($"ANCS service lookup: {services.Status}, count={services.Services.Count}");
if (services.Services.Count == 0)
{
    var all = await phone.GetGattServicesAsync(BluetoothCacheMode.Uncached);
    Log($"all services ({all.Status}): {string.Join(", ", all.Services.Select(x => x.Uuid))}");
    return;
}
var service = services.Services[0];
var access = await service.RequestAccessAsync();
Log($"service access: {access}");
var open = await service.OpenAsync(GattSharingMode.SharedReadAndWrite);
Log($"open: {open}");

async Task<GattCharacteristic?> Find(Guid id, string name)
{
    var r = await service.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached);
    Log($"{name}: {r.Status} count={r.Characteristics.Count}");
    return r.Characteristics.FirstOrDefault();
}
var ns = await Find(notificationSource, "notification source");
var cp = await Find(controlPoint, "control point");
var ds = await Find(dataSource, "data source");
if (ns is null || cp is null || ds is null) return;

var pending = new List<byte>();
int sampled = 0;
ds.ValueChanged += (_, e) =>
{
    // Data Source: CommandID(0) UID(4) then [AttrID(1) Len(2) Value]... (may come in several packets).
    Log($"  raw data source: {Convert.ToHexString(e.CharacteristicValue.ToArray())}");
    pending.AddRange(e.CharacteristicValue.ToArray());
    var b = pending.ToArray();
    if (b.Length < 5 || b[0] != 0) return;
    int i = 5;
    var parts = new List<string>();
    while (i + 3 <= b.Length)
    {
        int attr = b[i], len = b[i + 1] | (b[i + 2] << 8);
        if (i + 3 + len > b.Length) return;   // wait for the rest
        parts.Add($"{(attr switch { 0 => "app", 1 => "title", 3 => "message", _ => attr.ToString() })}='{Encoding.UTF8.GetString(b, i + 3, len)}'");
        i += 3 + len;
    }
    if (parts.Count >= 3) { Log("  " + string.Join("  ", parts)); pending.Clear(); }
};
ns.ValueChanged += async (_, e) =>
{
    // Notification Source: EventID, EventFlags, CategoryID, CategoryCount, NotificationUID (4 bytes, LE).
    var b = e.CharacteristicValue.ToArray();
    if (b.Length < 8) return;
    string ev = b[0] switch { 0 => "added", 1 => "modified", 2 => "removed", _ => b[0].ToString() };
    Log($"notification {ev}: category={b[2]} uid={BitConverter.ToUInt32(b, 4)} preexisting={(b[1] & 4) != 0}");
    bool preexisting = (b[1] & 4) != 0;
    if (b[0] != 0 || (preexisting && Interlocked.Increment(ref sampled) > 3)) return;   // new ones, plus 3 existing as a sample
    // GetNotificationAttributes(0) + UID + AppIdentifier(0), Title(1, max 64), Message(3, max 128).
    var cmd = new byte[] { 0, b[4], b[5], b[6], b[7], 0, 1, 64, 0, 3, 128, 0 };
    var w = new DataWriter();
    w.WriteBytes(cmd);
    var status = await cp.WriteValueWithResultAsync(w.DetachBuffer(), GattWriteOption.WriteWithResponse);
    if (status.Status != GattCommunicationStatus.Success) Log($"  control point write: {status.Status} {status.ProtocolError}");
};

// Unsubscribe first, so the iPhone sees a fresh subscription (it then resends its current notifications).
await ns.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(GattClientCharacteristicConfigurationDescriptorValue.None);
await ds.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(GattClientCharacteristicConfigurationDescriptorValue.None);
await Task.Delay(500);
var dsSub = await ds.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
Log($"subscribe data source: {dsSub.Status} {dsSub.ProtocolError}");
var nsSub = await ns.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
Log($"subscribe notification source: {nsSub.Status} {nsSub.ProtocolError}");
Log($"listening for {seconds} s: send yourself a notification now (a message, a reminder...).");
await Task.Delay(TimeSpan.FromSeconds(seconds));
// Keep the GATT objects (and their ValueChanged subscriptions) alive until here: in a Release build the GC may
// otherwise collect them during the wait, and their events silently stop.
GC.KeepAlive(session); GC.KeepAlive(service); GC.KeepAlive(ns); GC.KeepAlive(cp); GC.KeepAlive(ds); GC.KeepAlive(publisher); GC.KeepAlive(own);
Log("done");
