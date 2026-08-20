using System;

namespace Shokunin.Statecharts.Runtime;

public sealed class ConcurrencyException(string message) : Exception(message);
