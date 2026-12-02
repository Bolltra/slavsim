using System;
using System.Collections.Generic;
using System.Linq;
using Mx43Sim.Core.Cfg;
using Mx43Sim.Core.Domain;
using Mx43Sim.Core.Modbus;

namespace Mx43Sim.Core.Sim;

/// <summary>
/// Glue between a parsed Mx43Config, the Modbus register store and the
/// GUI/script layer. Owns the list of 264 detector slots, lets the
/// caller set a simulated measurement, and automatically derives the
/// alarm bits from the configured thresholds.
///
/// The simulation rule is: a measurement crossing an instantaneous
/// threshold latches the corresponding bit. Crossing an underscale or
/// overscale threshold latches those bits. Crossing the out-of-range
/// threshold latches the Fault + OutOfRange bits (MX43 standard
/// behavior). The user can override this by calling SetAlarm directly
/// (e.g. for "force alarm" buttons in the UI).
/// </summary>
public sealed class Mx43Simulator
{
    private readonly Mx43RegisterStore _store;
    private Mx43Config? _config;
    private AddressList? _addresses;

    public Mx43Config? Config => _config;
    public AddressList? Addresses => _addresses;
    public Mx43RegisterStore Store => _store;

    public Mx43Simulator(Mx43RegisterStore store) { _store = store; }

    public void Load(Mx43Config config, AddressList? addresses = null)
    {
        _config = config;
        _addresses = addresses;
        foreach (var d in _store.Detectors) d.Config = null;
        foreach (var s in config.Sensors)
        {
            int idx = s.Index;
            if (idx >= 0 && idx < _store.Detectors.Length)
            {
                _store.Detectors[idx].Config = s;
                _store.Detectors[idx].Enabled = true;
            }
        }
        // Oxygen detectors start at normal atmospheric concentration (21.0%).
        // Other detectors start at zero, with no active alarms.
        foreach (var d in _store.Detectors)
        {
            d.Measurement = d.Config is { ShortGasName: var gas } &&
                            string.Equals(gas, "O2", StringComparison.OrdinalIgnoreCase)
                ? (short)210
                : (short)0;
            d.ActiveAlarms = AlarmBits.None;
        }
        Repack();
    }

    public void Repack()
    {
        if (_config is null) return;
        _store.Pack(_config);
    }

    /// <summary>Recompute and publish the configuration CRC32 into registers 2600..2601.</summary>
    public uint RefreshCrc32() => _store.RefreshCrc32();

    /// <summary>
    /// Set the live measurement for one detector. Recomputes the
    /// active-alarm bits from the configured thresholds and writes both
    /// measurement + alarm registers so the next Modbus read returns
    /// the new values.
    /// </summary>
    public void SetMeasurement(int line, int det, short value)
    {
        int idx = StateIndexFor(line, det);
        if (idx < 0 || idx >= _store.Detectors.Length) return;
        var d = _store.Detectors[idx];
        d.Measurement = value;
        d.ActiveAlarms = ComputeAlarms(d);
        int mReg = MeasurementRegFor(d);
        int aReg = AlarmRegFor(d);
        _store.WriteReg(mReg, value);
        _store.WriteRegU(aReg, (ushort)d.ActiveAlarms);
    }

    /// <summary>Override the alarm bits for one detector (e.g. "force alarm").</summary>
    public void SetAlarm(int line, int det, AlarmBits bits)
    {
        int idx = StateIndexFor(line, det);
        if (idx < 0 || idx >= _store.Detectors.Length) return;
        var d = _store.Detectors[idx];
        d.ActiveAlarms = bits;
        int reg = AlarmRegFor(d);
        _store.WriteRegU(reg, (ushort)bits);
    }

    /// <summary>Baseline measurement a detector starts at (O2 = 21.0%, others 0).</summary>
    public static short BaselineMeasurement(DetectorState d)
        => d.Config is { ShortGasName: var gas } &&
           string.Equals(gas, "O2", StringComparison.OrdinalIgnoreCase)
            ? (short)210
            : (short)0;

    /// <summary>Reset a detector: measurement back to baseline and alarms cleared.</summary>
    public void ResetDetector(int line, int det)
    {
        int idx = StateIndexFor(line, det);
        if (idx < 0 || idx >= _store.Detectors.Length) return;
        var d = _store.Detectors[idx];
        d.Measurement = BaselineMeasurement(d);
        d.ActiveAlarms = AlarmBits.None;
        _store.WriteReg(MeasurementRegFor(d), d.Measurement);
        _store.WriteRegU(AlarmRegFor(d), (ushort)AlarmBits.None);
    }

    /// <summary>Set the detector STATUS word exposed in its configuration block.</summary>
    public void SetEnabled(int line, int det, bool enabled)
    {
        int idx = StateIndexFor(line, det);
        if (idx < 0 || idx >= _store.Detectors.Length) return;
        _store.Detectors[idx].Enabled = enabled;
        _store.RefreshCrc32();
    }

    public void SetEnabled(Sensor sensor, bool enabled)
    {
        if (sensor.Index < 0 || sensor.Index >= _store.Detectors.Length) return;
        _store.Detectors[sensor.Index].Enabled = enabled;
        _store.RefreshCrc32();
    }

    public bool GetEnabled(int line, int det)
    {
        int idx = StateIndexFor(line, det);
        return idx >= 0 && idx < _store.Detectors.Length && _store.Detectors[idx].Enabled;
    }

    public bool GetEnabled(Sensor sensor)
        => sensor.Index >= 0 && sensor.Index < _store.Detectors.Length && _store.Detectors[sensor.Index].Enabled;

    public short GetMeasurement(int line, int det)
    {
        int idx = StateIndexFor(line, det);
        return idx < 0 || idx >= _store.Detectors.Length ? (short)0 : _store.Detectors[idx].Measurement;
    }

    public AlarmBits GetAlarm(int line, int det)
    {
        int idx = StateIndexFor(line, det);
        return idx < 0 || idx >= _store.Detectors.Length ? AlarmBits.None : _store.Detectors[idx].ActiveAlarms;
    }

    private int StateIndexFor(int line, int det)
    {
        var sensor = _config?.Sensors.FirstOrDefault(s => s.Line == line && s.Detector == det);
        return sensor?.Index ?? ((line - 1) * 32 + (det - 1));
    }

    private static int MeasurementRegFor(DetectorState d)
    {
        if (d.Config is { IsAnalog: true } sensor) return Mx43AddressMap.MeasurementRegFor(sensor);
        return d.IsAnalog
            ? Mx43AddressMap.AnalogMeasurementRegFor(d.Detector - 32)
            : Mx43AddressMap.MeasurementRegFor(d.Line, d.Detector);
    }

    private static int AlarmRegFor(DetectorState d)
    {
        if (d.Config is { IsAnalog: true } sensor) return Mx43AddressMap.AlarmRegFor(sensor);
        return d.IsAnalog
            ? Mx43AddressMap.AnalogAlarmRegFor(d.Detector - 32)
            : Mx43AddressMap.AlarmRegFor(d.Line, d.Detector);
    }

    /// <summary>
    /// Derive the active alarm bits from the configured thresholds.
    /// MX43 semantics:
    ///   - Alarm 1/2/3 follow each threshold's configured rising/falling direction
    ///   - Underscale / Overscale latch when value reaches or passes the scale threshold
    ///   - Fault latches when value reaches or drops below the downward Fault threshold
    ///   - OutOfRange latches when value reaches or exceeds OutOfRange threshold (also sets Fault)
    /// Only the bits whose corresponding Enable bit is set are returned.
    /// </summary>
    public static AlarmBits ComputeAlarms(DetectorState d)
    {
        if (d.Config is null) return AlarmBits.None;
        var c = d.Config;
        int v = d.Measurement;
        AlarmBits b = AlarmBits.None;

        if (ThresholdCrossed(v, c.Thresholds.Inst1, c.EdgeFlags, AlarmEdge.Inst1)) b |= AlarmBits.Inst1;
        if (ThresholdCrossed(v, c.Thresholds.Inst2, c.EdgeFlags, AlarmEdge.Inst2)) b |= AlarmBits.Inst2;
        if (ThresholdCrossed(v, c.Thresholds.Inst3, c.EdgeFlags, AlarmEdge.Inst3)) b |= AlarmBits.Inst3;
        if (ThresholdCrossed(v, c.Thresholds.Avg1,  c.EdgeFlags, AlarmEdge.Avg1))  b |= AlarmBits.Inst1;
        if (ThresholdCrossed(v, c.Thresholds.Avg2,  c.EdgeFlags, AlarmEdge.Avg2))  b |= AlarmBits.Inst2;
        if (ThresholdCrossed(v, c.Thresholds.Avg3,  c.EdgeFlags, AlarmEdge.Avg3))  b |= AlarmBits.Inst3;

        if (c.Thresholds.Underscale != 0 && v <= c.Thresholds.Underscale) b |= AlarmBits.Underscale;
        if (c.Thresholds.Overscale  != 0 && v >= c.Thresholds.Overscale)  b |= AlarmBits.Overscale;
        if (c.Thresholds.Fault      != 0 && v <= c.Thresholds.Fault)      b |= AlarmBits.Fault;
        if (c.Thresholds.OutOfRange != 0 && v >= c.Thresholds.OutOfRange)
        {
            b |= AlarmBits.OutOfRange;
            b |= AlarmBits.Fault;
        }

        // Mask by enable flags. The active-alarm register only has
        // Alarm1/2/3 bits; averaged alarms use the same output bits as
        // their instantaneous counterparts.
        var allowed = c.EnableFlags;
        AlarmBits enabled = AlarmBits.None;
        if ((allowed & (AlarmEnable.Inst1 | AlarmEnable.Avg1)) != 0) enabled |= AlarmBits.Inst1;
        if ((allowed & (AlarmEnable.Inst2 | AlarmEnable.Avg2)) != 0) enabled |= AlarmBits.Inst2;
        if ((allowed & (AlarmEnable.Inst3 | AlarmEnable.Avg3)) != 0) enabled |= AlarmBits.Inst3;
        b = (b & enabled) | (b & (AlarmBits.Underscale | AlarmBits.Overscale | AlarmBits.Fault | AlarmBits.OutOfRange));
        return b;
    }

    private static bool ThresholdCrossed(int value, int threshold, AlarmEdge edges, AlarmEdge alarm)
        => threshold != 0 && ((edges & alarm) != 0 ? value >= threshold : value <= threshold);
}
