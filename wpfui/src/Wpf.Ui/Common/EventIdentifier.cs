// This Source Code Form is subject to the terms of the MIT License.
// If a copy of the MIT was not distributed with this file, You can obtain one at https://opensource.org/licenses/MIT.
// Copyright (C) Leszek Pomianowski and WPF UI Contributors.
// All Rights Reserved.

using System;
using Wpf.Ui.Extensions;

namespace Wpf.Ui.Common;

/// <summary>
/// Class used to create identifiers of threads or tasks that can be performed multiple times within one instance.
/// <see cref="Current"/> is a strictly increasing counter value.
/// </summary>
internal class EventIdentifier
{
    /// <summary>
    /// Current identifier.
    /// </summary>
    public long Current { get; internal set; } = 0;

    private long _counter;

    /// <summary>
    /// Creates and gets the next identifier.
    /// </summary>
    public long GetNext()
    {
        UpdateIdentifier();

        return Current;
    }

    /// <summary>
    /// Checks if the identifiers are the same.
    /// </summary>
    public bool IsEqual(long storedId) => Current == storedId;

    /// <summary>
    /// Creates and assigns a strictly increasing value. A
    /// microsecond timestamp could repeat for two calls in the
    /// same tick, making a stale async continuation look current.
    /// </summary>
    private void UpdateIdentifier() =>
        Current = System.Threading.Interlocked.Increment(ref _counter);
}
