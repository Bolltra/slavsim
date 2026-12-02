using System;
using Mx43Sim.Core.Domain;

namespace Mx43Sim.Core.Modbus;

/// <summary>
/// In-memory representation of the MX43 holding-register space. Holds
/// 264 detector slots (256 digital + 8 analog) and exposes them as a single
/// 0..2700 register array indexed by Modbus address (1-based).
///
/// Reads use the Modbus 1-based numbering but the underlying array is
/// 0-based; <see cref="Reg"/> converts.
///
/// Writes are guarded by a simple lock so that the GUI can poke values
/// while the Modbus server is responding to clients.
/// </summary>
public sealed class Mx43RegisterStore
{
    private readonly object _lock = new();
    private readonly short[] _regs;
    private readonly DetectorState[] _detectors;
    private uint _secondCounter;
    private uint _crc32;
    private bool _autoCrc;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public Mx43RegisterStore()
    {
        // 2704 registers covers all defined addresses with some headroom.
        _regs = new short[2704];
        _detectors = new DetectorState[Mx43AddressMap.TotalDetectors + Mx43AddressMap.AnalogChannels];
        for (int line = 1; line <= Mx43AddressMap.Lines; line++)
        {
            for (int det = 1; det <= Mx43AddressMap.DetectorsPerLine; det++)
            {
                int idx = (line - 1) * Mx43AddressMap.DetectorsPerLine + (det - 1);
                _detectors[idx] = new DetectorState(line, det);
            }
        }
        for (int ch = 1; ch <= Mx43AddressMap.AnalogChannels; ch++)
        {
            int idx = Mx43AddressMap.TotalDetectors + (ch - 1);
            _detectors[idx] = new DetectorState(1, 32 + ch) { Enabled = false };
        }
    }

    public DetectorState[] Detectors => _detectors;

    public uint Crc32
    {
        get
        {
            lock (_lock)
            {
                if (_autoCrc) RefreshCrcLocked();
                return _crc32;
            }
        }
        set
        {
            lock (_lock)
            {
                _autoCrc = false;
                _crc32 = value;
                Write32Locked(Mx43AddressMap.InfoCrcMsw, _crc32);
            }
        }
    }

    public uint SecondCounter
    {
        get { lock (_lock) return _secondCounter; }
        set { lock (_lock) _secondCounter = value; }
    }

    /// <summary>Convert 1-based Modbus address to 0-based array index, with bounds check.</summary>
    public int Idx(int address) => address - 1;

    public short ReadReg(int address)
    {
        if (address < 1 || address > _regs.Length) return 0;
        lock (_lock)
        {
            if (_autoCrc && (address == Mx43AddressMap.InfoCrcMsw || address == Mx43AddressMap.InfoCrcLsw))
                RefreshCrcLocked();
            return _regs[address - 1];
        }
    }

    public ushort ReadRegU(int address) => (ushort)ReadReg(address);

    public void WriteReg(int address, short value)
    {
        if (address < 1 || address > _regs.Length) return;
        lock (_lock)
        {
            if (address == Mx43AddressMap.InfoCrcMsw || address == Mx43AddressMap.InfoCrcLsw)
                _autoCrc = false;
            _regs[address - 1] = value;
        }
    }

    public void WriteRegU(int address, ushort value) => WriteReg(address, (short)value);

    public short[] ReadRange(int start, int count)
    {
        var result = new short[count];
        lock (_lock)
        {
            if (TryReadConfigRangeLocked(start, result)) return result;

            int end = start + count - 1;
            if (_autoCrc && count > 0 && start <= Mx43AddressMap.InfoCrcLsw && end >= Mx43AddressMap.InfoCrcMsw)
                RefreshCrcLocked();

            for (int i = 0; i < count; i++)
            {
                int addr = start + i;
                result[i] = (addr >= 1 && addr <= _regs.Length) ? _regs[addr - 1] : (short)0;
            }
        }
        return result;
    }

    /// <summary>Write a 32-bit value to two adjacent registers (MSW first).</summary>
    public void Write32(int startReg, uint value)
    {
        WriteRegU(startReg,     (ushort)(value >> 16));   // MSW at first
        WriteRegU(startReg + 1, (ushort)(value & 0xFFFF));
    }

    /// <summary>
    /// Recompute the IEEE 802.3 CRC-32 over all configured detector configuration
    /// blocks and write it into INFO registers 2600..2601 (MSW, LSW).
    /// </summary>
    public uint RefreshCrc32()
    {
        lock (_lock)
        {
            _autoCrc = true;
            return RefreshCrcLocked();
        }
    }

    /// <summary>Re-pack the entire register space from the in-memory detector state.</summary>
    public void Pack(Mx43Config cfg)
    {
        lock (_lock)
        {
            // Reset the entire 2704-register space to 0 first.
            Array.Clear(_regs, 0, _regs.Length);

            foreach (var d in _detectors)
            {
                if (d.Config is null) continue;
                PackOne(d);
            }

            // INFO
            _autoCrc = true;
            RefreshCrcLocked();
            Write32Locked(Mx43AddressMap.InfoCounterMsw, _secondCounter);
        }
    }

    private void PackOne(DetectorState d)
    {
        // Measurement/alarm registers are linear. Configuration registers
        // are virtual request addresses handled by ReadRange(), otherwise
        // each detector's 68-word text block would spill into the next
        // detector address and produce shifted names.
        int measurementReg;
        int alarmReg;
        if (d.IsAnalog)
        {
            int ch = d.Detector - 32;
            measurementReg = Mx43AddressMap.AnalogMeasurementRegFor(ch);
            alarmReg       = Mx43AddressMap.AnalogAlarmRegFor(ch);
        }
        else
        {
            measurementReg = Mx43AddressMap.MeasurementRegFor(d.Line, d.Detector);
            alarmReg       = Mx43AddressMap.AlarmRegFor(d.Line, d.Detector);
        }
        WriteRegLocked(measurementReg, d.Measurement);
        WriteRegLocked(alarmReg,       (short)(ushort)d.ActiveAlarms);
    }

    private uint RefreshCrcLocked()
    {
        _crc32 = ComputeConfigCrc32Locked();
        Write32Locked(Mx43AddressMap.InfoCrcMsw, _crc32);
        return _crc32;
    }

    private uint ComputeConfigCrc32Locked()
    {
        uint crc = 0xFFFFFFFFu;
        var block = new short[Mx43AddressMap.ConfigBlockSize];
        for (int i = 0; i < _detectors.Length; i++)
        {
            var d = _detectors[i];
            if (d.Config is null) continue;

            // Include slot index so moving a detector between slots changes CRC.
            crc = Crc32UpdateUInt16(crc, (ushort)i);
            Array.Clear(block, 0, block.Length);
            FillConfigBlockLocked(d, block);
            for (int r = 0; r < block.Length; r++)
                crc = Crc32UpdateUInt16(crc, (ushort)block[r]);
        }
        return ~crc;
    }

    private void WriteRegLocked(int address, short value)
    {
        if (address >= 1 && address <= _regs.Length) _regs[address - 1] = value;
    }

    private void Write32Locked(int startReg, uint value)
    {
        WriteRegLocked(startReg,     (short)(ushort)(value >> 16));
        WriteRegLocked(startReg + 1, (short)(ushort)(value & 0xFFFF));
    }

    private bool TryReadConfigRangeLocked(int start, short[] result)
    {
        int detectorIndex;
        if (start >= Mx43AddressMap.ConfigBase && start <= Mx43AddressMap.ConfigEnd)
        {
            detectorIndex = start - Mx43AddressMap.ConfigBase;
        }
        else if (start >= Mx43AddressMap.AnalogConfigBase && start <= Mx43AddressMap.AnalogConfigEnd)
        {
            detectorIndex = Mx43AddressMap.TotalDetectors + (start - Mx43AddressMap.AnalogConfigBase);
        }
        else
        {
            return false;
        }

        if (detectorIndex < 0 || detectorIndex >= _detectors.Length) return true;
        var d = _detectors[detectorIndex];
        if (d.Config is null) return true;

        FillConfigBlockLocked(d, result);
        return true;
    }

    private static void FillConfigBlockLocked(DetectorState d, short[] result)
    {
        var c = d.Config!;
        WriteUtf16(result, 0,  c.Label,        16);
        WriteU16  (result, 16, (ushort)(d.Enabled ? 1 : 0));
        WriteUtf16(result, 17, string.IsNullOrWhiteSpace(c.FullGasName) ? c.ShortGasName : c.FullGasName, 20);
        WriteU16  (result, 37, (ushort)c.Range);
        WriteU16  (result, 38, (ushort)c.DisplayFormat);
        WriteUtf16(result, 39, c.Unit,         5);
        WriteUtf16(result, 44, c.ShortGasName, 6);
        WriteU16  (result, 50, (ushort)c.BarLed);
        WriteI16  (result, 51, (short)c.Thresholds.Inst1);
        WriteI16  (result, 52, (short)c.Thresholds.Inst2);
        WriteI16  (result, 53, (short)c.Thresholds.Inst3);
        WriteI16  (result, 54, (short)c.Thresholds.Avg1);
        WriteI16  (result, 55, (short)c.Thresholds.Avg2);
        WriteI16  (result, 56, (short)c.Thresholds.Avg3);
        WriteI16  (result, 57, (short)c.Thresholds.Underscale);
        WriteI16  (result, 58, (short)c.Thresholds.Overscale);
        WriteI16  (result, 59, (short)c.Thresholds.Fault);
        WriteI16  (result, 60, (short)c.Thresholds.OutOfRange);
        WriteU16  (result, 61, (ushort)c.AveragingTime1);
        WriteU16  (result, 62, (ushort)c.AveragingTime2);
        WriteU16  (result, 63, (ushort)c.AveragingTime3);
        WriteU16  (result, 64, (ushort)c.Hysteresis);
        WriteU16  (result, 65, (ushort)c.EnableFlags);
        WriteU16  (result, 66, (ushort)c.AckFlags);
        WriteU16  (result, 67, (ushort)c.EdgeFlags);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32UpdateByte(uint crc, byte b)
        => (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];

    private static uint Crc32UpdateUInt16(uint crc, ushort value)
    {
        crc = Crc32UpdateByte(crc, (byte)(value >> 8));
        crc = Crc32UpdateByte(crc, (byte)(value & 0xFF));
        return crc;
    }

    private static void WriteU16(short[] regs, int offset, ushort value)
    {
        if ((uint)offset < (uint)regs.Length) regs[offset] = (short)value;
    }

    private static void WriteI16(short[] regs, int offset, short value)
    {
        if ((uint)offset < (uint)regs.Length) regs[offset] = value;
    }

    private static void WriteUtf16(short[] regs, int offset, string text, int registerCount)
    {
        if (registerCount <= 0 || offset >= regs.Length) return;
        int maxChars = Math.Min(text?.Length ?? 0, registerCount - 1);
        for (int i = 0; i < maxChars && offset + i < regs.Length; i++)
        {
            char c = text![i];
            regs[offset + i] = (short)(char.IsControl(c) ? '?' : c);
        }
    }

}
