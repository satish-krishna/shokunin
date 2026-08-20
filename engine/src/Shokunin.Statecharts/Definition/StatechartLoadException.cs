using System;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoadException(string message) : Exception(message);
