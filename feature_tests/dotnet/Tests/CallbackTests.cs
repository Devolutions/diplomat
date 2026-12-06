using System;
using System.Runtime.CompilerServices;
using Somelib;
using Xunit;

namespace Somelib.FeatureTests;

// `impl Fn` / `impl FnMut` parameters: Rust calls back into a managed delegate,
// either during the call that received it or later, from the object that kept it.
public class CallbackTests
{
    // The object a test's delegate captures. Once Rust lets go of the delegate,
    // nothing else holds this, so it can be collected.
    private sealed class Captured
    {
        public int Calls;
    }

    [Fact]
    public void Callback_ReceivesArgumentAndReturnsValue()
    {
        // Rust calls `f(10 + x)`.
        Assert.Equal(30, CallbackWrapper.TestMultiArgCallback(v => v * 2, 5));
    }

    [Fact]
    public void Callback_WithoutArgumentsOrReturnValue_IsCalledOnce()
    {
        int calls = 0;
        Assert.Equal(-5, CallbackWrapper.TestNoArgs(() => calls++));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Callback_ReceivesStructByValue()
    {
        // Rust passes `CallbackTestingStruct { x: 1, y: 5 }`.
        Assert.Equal(15, CallbackWrapper.TestCbWithStruct(s => s.X * 10 + s.Y));
    }

    [Fact]
    public void TwoCallbacks_EachRunsItsOwnDelegate()
    {
        // Rust returns `f() + g(5)`.
        Assert.Equal(107, CallbackWrapper.TestMultipleCbArgs(() => 100, v => v + 2));
    }

    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, -10)]
    public void Callback_ReturnsEnumAndStruct(bool flag, int expectedX)
    {
        // Rust sets `y` to 20 when the first callback returns `User`, 30 otherwise,
        // and returns whatever the second callback returns.
        CallbackTestingStruct result = CallbackWrapper.TestEnumAndStructReturnCb(
            flag,
            (seenFlag, offered) => seenFlag ? offered : FFIError.Ffi,
            s => new CallbackTestingStruct { X = s.X, Y = s.Y + 1 });

        Assert.Equal(expectedX, result.X);
        Assert.Equal(flag ? 21 : 31, result.Y);
    }

    [Fact]
    public void Callback_ReceivesUtf8String()
    {
        string? seen = null;
        int len = CallbackWrapper.TestStrCbArg(s =>
        {
            seen = s;
            return s.Length;
        });

        Assert.Equal("bananna", seen);
        Assert.Equal(7, len);
    }

    [Fact]
    public void Callback_ReceivesByteSlice()
    {
        byte[]? seen = null;
        CallbackWrapper.TestSliceCbArg(new byte[] { 1, 2, 3 }, bytes => seen = bytes);
        Assert.Equal(new byte[] { 1, 2, 3 }, seen);
    }

    [Fact]
    public void Callback_CopiesAllSliceAndStringTypes_IncludingEmpty()
    {
        bool nonEmpty = CallbackWrapper.TestSlicesCb(false, (u8s, u16s, u32s, utf8, rawUtf8, utf16) =>
        {
            Assert.Equal(new byte[] { 1, 2, 255 }, u8s);
            Assert.Equal(new ushort[] { 10, 65535 }, u16s);
            Assert.Equal(new uint[] { 100, 0xDEAD_BEEFu }, u32s);
            Assert.Equal("hello", utf8);
            Assert.Equal(new byte[] { 0xFF, 0x00, (byte)'r', (byte)'a', (byte)'w' }, rawUtf8);
            Assert.Equal("hi😀", utf16);
            return true;
        });
        Assert.True(nonEmpty);

        bool empty = CallbackWrapper.TestSlicesCb(true, (u8s, u16s, u32s, utf8, rawUtf8, utf16) =>
        {
            Assert.Empty(u8s);
            Assert.Empty(u16s);
            Assert.Empty(u32s);
            Assert.Equal(string.Empty, utf8);
            Assert.Empty(rawUtf8);
            Assert.Equal(string.Empty, utf16);
            return false;
        });
        Assert.False(empty);
    }

    [Fact]
    public void Callback_ReceivesBorrowedOpaque_AndInvalidatesItAfterReturn()
    {
        using CallbackBuffer buf = CallbackBuffer.New("Bananna");
        CallbackBuffer? escaped = null;

        CallbackWrapper.TestDisposableOpaqueCbArg(op =>
        {
            escaped = op;
            op.Set("split");
        }, buf);

        Assert.Equal("split", buf.Get());
        Assert.NotNull(escaped);
        Assert.Throws<ObjectDisposedException>(() => _ = escaped!.Get());

        // Disposing the borrowed view inside the callback is idempotent with the
        // invoker's finally cleanup and does not free Rust's buffer.
        CallbackWrapper.TestDisposableOpaqueCbArg(op =>
        {
            op.Set("updated");
            op.Dispose();
        }, buf);

        Assert.Equal("updated", buf.Get());
    }

    [Fact]
    public void Callback_BorrowedOpaque_RejectsCrossThreadUse()
    {
        using CallbackBuffer buf = CallbackBuffer.New("initial");
        Exception? backgroundError = null;

        CallbackWrapper.TestDisposableOpaqueCbArg(op =>
        {
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    op.Set("from-other-thread");
                }
                catch (Exception ex)
                {
                    backgroundError = ex;
                }
            });
            thread.Start();
            thread.Join();
        }, buf);

        Assert.IsType<InvalidOperationException>(backgroundError);
        Assert.Equal("initial", buf.Get());
    }

    [Fact]
    public void Callback_ReceivesOwnedAndOptionalOwnedOpaques_AndTransfersOwnership()
    {
        CallbackBuffer? keptFirst = null;
        CallbackBuffer? keptSecond = null;

        CallbackWrapper.TestOwnedOpaqueCb(true, (tag, first, second) =>
        {
            Assert.Equal("tag", tag);
            keptFirst = first;
            keptSecond = second;
        });

        using (keptFirst)
        using (keptSecond)
        {
            Assert.NotNull(keptFirst);
            Assert.NotNull(keptSecond);
            Assert.Equal("owned-first", keptFirst!.Get());
            Assert.Equal("owned-second", keptSecond!.Get());
            keptFirst.Set("still-owned");
            Assert.Equal("still-owned", keptFirst.Get());
        }

        CallbackBuffer? keptOnly = null;
        CallbackWrapper.TestOwnedOpaqueCb(false, (tag, first, second) =>
        {
            Assert.Equal("tag", tag);
            Assert.Null(second);
            keptOnly = first;
        });

        using (keptOnly)
        {
            Assert.NotNull(keptOnly);
            Assert.Equal("owned-first", keptOnly!.Get());
        }
    }

    [Fact]
    public void Callback_SharedBorrowedOpaque_RejectsMutation_AndHandlesNullOptional()
    {
        using CallbackBuffer buf = CallbackBuffer.New("readonly");
        CallbackBuffer? escapedPrimary = null;
        CallbackBuffer? escapedOptional = null;

        CallbackWrapper.TestSharedAndOptOpaqueCb(true, buf, (primary, opt) =>
        {
            escapedPrimary = primary;
            escapedOptional = opt;
            Assert.Equal("readonly", primary.Get());
            Assert.NotNull(opt);
            Assert.Equal("readonly", opt!.Get());
        });

        Assert.Throws<ObjectDisposedException>(() => _ = escapedPrimary!.Get());
        Assert.Throws<ObjectDisposedException>(() => _ = escapedOptional!.Get());

        CallbackWrapper.TestSharedAndOptOpaqueCb(false, buf, (primary, opt) =>
        {
            Assert.Equal("readonly", primary.Get());
            Assert.Null(opt);
            // A `&CallbackBuffer` cannot be used for a `&mut self` call.
            Assert.Throws<InvalidOperationException>(() => primary.Set("nope"));
        });
        Assert.Equal("readonly", buf.Get());
    }

    [Fact]
    public void NullCallback_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => CallbackWrapper.TestNoArgs(null!));
    }

    [Fact]
    public void StoredCallback_RunsOnLaterCalls()
    {
        CallbackHolder holder = CallbackHolder.New(v => v + 1);
        TestGc.DrainFinalizers();
        Assert.Equal(4, holder.Call(3));
        Assert.Equal(8, holder.Call(7));
        GC.KeepAlive(holder);
    }

    [Fact]
    public void StoredMutableCallback_KeepsItsState()
    {
        int total = 0;
        MutableCallbackHolder holder = MutableCallbackHolder.New(v => total += v);
        Assert.Equal(2, holder.Call(2));
        Assert.Equal(5, holder.Call(3));
        GC.KeepAlive(holder);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CallOnce()
    {
        Captured captured = new Captured();
        CallbackWrapper.TestNoArgs(() => captured.Calls++);
        Assert.Equal(1, captured.Calls);
        return new WeakReference(captured);
    }

    [Fact]
    public void Callback_IsReleasedWhenTheCallReturns()
    {
        WeakReference captured = CallOnce();
        TestGc.ForceUntil(() => !captured.IsAlive);
        Assert.False(captured.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (CallbackHolder, WeakReference) Store()
    {
        Captured captured = new Captured();
        CallbackHolder holder = CallbackHolder.New(v => v + captured.Calls++);
        return (holder, new WeakReference(captured));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference StoreThenDropHolder()
    {
        (CallbackHolder holder, WeakReference captured) = Store();
        TestGc.DrainFinalizers();
        Assert.True(captured.IsAlive);
        Assert.Equal(1, holder.Call(1));
        return captured;
    }

    [Fact]
    public void StoredCallback_LivesAsLongAsItsHolder()
    {
        WeakReference captured = StoreThenDropHolder();
        TestGc.ForceUntil(() => !captured.IsAlive);
        Assert.False(captured.IsAlive);
    }
}
