using System.Reflection;
using Spotlight.Services.Calc;
using Xunit;

namespace Spotlight.Tests;

public sealed class CalculatorTests
{
    private static readonly MethodInfo TryEvaluateMethod =
        typeof(CalculatorService).Assembly
            .GetType("Spotlight.Services.Calc.ExpressionParser", throwOnError: true)!
            .GetMethod("TryEvaluate", BindingFlags.Public | BindingFlags.Static)!;

    private static bool TryEvaluate(string input, out double result)
    {
        object?[] args = [input, 0d];
        bool ok = (bool)TryEvaluateMethod.Invoke(null, args)!;
        result = (double)args[1]!;
        return ok;
    }

    [Theory]
    [InlineData("2+3*4", 14)]
    [InlineData("(2+3)*4", 20)]
    [InlineData("2*3^2", 18)]
    [InlineData("2^3^2", 512)]
    [InlineData("10-3-2", 5)]
    [InlineData("20/4/2", 2.5)]
    public void TryEvaluate_And_TryCalculate_RespectOperatorPrecedenceAndRightAssociativePower(
        string expression,
        double expected)
    {
        Assert.True(TryEvaluate(expression, out double parsed));
        Assert.Equal(expected, parsed, precision: 10);

        Assert.True(CalculatorService.TryCalculate(expression, out CalculationResult calc));
        Assert.Equal(expected, calc.Value, precision: 10);
    }

    [Fact]
    public void Comma_OutsideFunctionIsDecimal_InsideFunctionIsArgumentSeparator()
    {
        Assert.True(TryEvaluate("1200*1,18", out double decimalResult));
        Assert.Equal(1416d, decimalResult, precision: 10);

        Assert.True(CalculatorService.TryCalculate("1200*1,18", out CalculationResult decimalCalc));
        Assert.Equal(1416d, decimalCalc.Value, precision: 10);

        Assert.True(TryEvaluate("pow(2,8)", out double powResult));
        Assert.Equal(256d, powResult, precision: 10);

        Assert.True(CalculatorService.TryCalculate("pow(2,8)", out CalculationResult powCalc));
        Assert.Equal(256d, powCalc.Value, precision: 10);
    }

    [Theory]
    [InlineData("200+10%", 220)]
    [InlineData("200-%18", 164)]
    [InlineData("50% + 1", 1.5)]
    [InlineData("50% + 10%", 0.55)]
    [InlineData("50% * 2", 1)]
    [InlineData("50% / 2", 0.25)]
    [InlineData("50% mod 2", 0.5)]
    public void ContextSensitivePercent_EvaluatesAsExpected(string expression, double expected)
    {
        Assert.True(TryEvaluate(expression, out double parsed));
        Assert.Equal(expected, parsed, precision: 10);

        Assert.True(CalculatorService.TryCalculate(expression, out CalculationResult calc));
        Assert.Equal(expected, calc.Value, precision: 10);
    }

    [Theory]
    [InlineData("log2(8)", 3)]
    [InlineData("log10(100)", 2)]
    [InlineData("sqrt(16)", 4)]
    [InlineData("round(1.567, 2)", 1.57)]
    public void MathFunctions_EvaluateCorrectly(string expression, double expected)
    {
        Assert.True(TryEvaluate(expression, out double parsed));
        Assert.Equal(expected, parsed, precision: 10);

        Assert.True(CalculatorService.TryCalculate(expression, out CalculationResult calc));
        Assert.Equal(expected, calc.Value, precision: 10);
    }

    [Theory]
    [InlineData("round(1.5, 20)")]
    [InlineData("round(1.5, -1)")]
    public void Round_WithOutOfRangeDigits_ReturnsFalseWithoutThrowing(string expression)
    {
        Assert.False(TryEvaluate(expression, out _));
        Assert.False(CalculatorService.TryCalculate(expression, out _));
    }

    [Theory]
    [InlineData("=1e-12")]
    [InlineData("10^-12")]
    public void SmallNonZeroValue_FormatsScientificallyAndNotAsZeroExponent(string expression)
    {
        Assert.True(TryEvaluate(expression, out double parsed));
        Assert.True(parsed > 0);
        Assert.Equal(1e-12, parsed, precision: 15);

        Assert.True(CalculatorService.TryCalculate(expression, out CalculationResult calc));
        Assert.Equal(1e-12, calc.Value, precision: 15);
        Assert.NotEqual("0e+0", calc.Display);
        Assert.Contains("1e-12", calc.Display, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlainNumberReturnsFalse_ForcedEqualsNumberReturnsTrue()
    {
        Assert.False(TryEvaluate("2026", out _));
        Assert.False(CalculatorService.TryCalculate("2026", out _));

        Assert.True(TryEvaluate("=2026", out double parsed));
        Assert.Equal(2026d, parsed, precision: 10);

        Assert.True(CalculatorService.TryCalculate("=2026", out CalculationResult calc));
        Assert.Equal(2026d, calc.Value, precision: 10);
        Assert.Equal("2026", calc.CopyText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("notepad")]
    [InlineData("1/0")]
    [InlineData("1 mod 0")]
    [InlineData("(1+2")]
    [InlineData("1+2abc")]
    [InlineData("unknown(1)")]
    public void InvalidOrNonMathInputs_ReturnFalseWithoutThrowing(string query)
    {
        Assert.False(TryEvaluate(query, out _));
        Assert.False(CalculatorService.TryCalculate(query, out _));
    }

    [Fact]
    public void TooLongExpression_IsRejectedByCalculatorService()
    {
        string longExpr = "1+" + string.Join("+", Enumerable.Repeat("1", 105));
        Assert.True(longExpr.Length > 200);
        Assert.False(CalculatorService.TryCalculate(longExpr, out _));
    }
}
