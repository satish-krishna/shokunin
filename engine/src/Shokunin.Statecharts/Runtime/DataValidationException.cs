using System;

namespace Shokunin.Statecharts.Runtime;

public sealed class DataValidationException(string message) : Exception(message);
