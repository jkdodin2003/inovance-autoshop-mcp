using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace InovanceAutoshop.Worker.Modbus;

/// <summary>
/// Direct soft-element parsing for the Modbus read-only subset. Only plain D word,
/// D bit and M bit operands are resolved; symbols, struct members, array elements and
/// composite operands are left unresolved so the caller reports them as such.
/// </summary>
public static partial class ModbusAddressParser
{
    [GeneratedRegex(@"^D(\d{1,9})(?:\.([0-9]|1[0-5]))?$", RegexOptions.IgnoreCase)]
    private static partial Regex DOperand();

    [GeneratedRegex(@"^M(\d{1,9})$", RegexOptions.IgnoreCase)]
    private static partial Regex MOperand();

    [GeneratedRegex(@"^M\d{1,9}$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectMControl();

    /// <summary>
    /// Attempts to resolve a local operand to a bit-offset range. Returns null when the
    /// operand is a symbol, struct member, array element or unknown area.
    /// </summary>
    public static ModbusBitRange? TryParseLocalRange(string? operand)
    {
        if (string.IsNullOrWhiteSpace(operand)) return null;
        string s = operand.Trim();

        Match d = DOperand().Match(s);
        if (d.Success)
        {
            int number = int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture);
            if (d.Groups[2].Success)
            {
                int bit = int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture);
                long start = number * 16L + bit;
                return new ModbusBitRange("D", start, start, "bit");
            }
            return new ModbusBitRange("D", number * 16L, number * 16L + 15, "bit");
        }

        Match m = MOperand().Match(s);
        if (m.Success)
        {
            int number = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return new ModbusBitRange("M", number, number, "bit");
        }

        return null;
    }

    /// <summary>
    /// True when the connection enable control is empty (native default) or a direct M bit,
    /// which the read-only subset can resolve without a symbol table.
    /// </summary>
    public static bool IsResolvedEnableControl(string? control) =>
        string.IsNullOrWhiteSpace(control) || DirectMControl().IsMatch(control.Trim());

    /// <summary>
    /// True when the triggered condition is a direct M bit or D bit event operand.
    /// Plain D word operands and named/array/struct operands are not resolved here.
    /// </summary>
    public static bool IsResolvedTriggerOperand(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition)) return false;
        string s = condition.Trim();
        if (DirectMControl().IsMatch(s)) return true;

        Match d = DOperand().Match(s);
        return d.Success && d.Groups[2].Success;
    }

    /// <summary>True when the cyclic condition is a plain non-negative digit period (empty means 0).</summary>
    public static bool TryParseCycleMs(string? condition, out int cycleMs)
    {
        cycleMs = 0;
        if (condition == null) return false;
        string s = condition.Trim();
        if (s.Length == 0)
        {
            cycleMs = 0;
            return true;
        }
        if (s.Length > 10) return false;
        if (!long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long value)) return false;
        if (value > int.MaxValue) return false;
        cycleMs = (int)value;
        return true;
    }
}
