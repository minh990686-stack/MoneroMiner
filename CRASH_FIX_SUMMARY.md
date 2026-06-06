# Monero Miner - App Crash Fix

## Problem
The application was disappearing/crashing when starting mining.

## Root Causes Identified & Fixed

### 1. **Exception Re-throw in Async Context (CRITICAL)**
**File:** `MainWindow.xaml.cs` - `BtnStart_ClickAsync()` method  
**Issue:** At line 227, the exception handler was re-throwing exceptions after logging them:
```csharp
catch (Exception ex)
{
	CrashLogger.LogCrashAuto(ex);
	AppendLog($"ERROR: {ex.Message}", "#F38BA8");
	SetMiningUiState(false);
	throw; // ❌ RE-THROW - Causes UI thread crash!
}
```

**Why This Crashes:**
- The `BtnStart_ClickAsync()` is called from a fire-and-forget sync handler (`BtnStart_Click`)
- Re-throwing unhandled exceptions in the async context propagates to the UI thread
- This causes an `UnhandledTaskException` which terminates the application

**Fix Applied:**
- Removed the `throw` statement
- Added error logging with `_isMining = false` to reset state
- Exceptions are already logged via `CrashLogger.LogCrashAuto()` before the catch block

```csharp
catch (Exception ex)
{
	CrashLogger.LogCrashAuto(ex);
	AppendLog($"ERROR: {ex.Message}", "#F38BA8");
	AppendLog($"Stack trace: {ex.StackTrace}", "#F38BA8");
	SetMiningUiState(false);
	_isMining = false;
	// DO NOT re-throw: this would crash the UI thread. The error is already logged.
}
```

### 2. **Unhandled Task Exception in Fire-and-Forget Pattern (CRITICAL)**
**File:** `MainWindow.xaml.cs` - `BtnStart_Click()` method  
**Issue:** The method was using a simple fire-and-forget pattern without proper exception capture:
```csharp
private void BtnStart_Click(object sender, RoutedEventArgs e)
{
	_ = BtnStart_ClickAsync(); // ❌ No continuation to handle exceptions!
}
```

**Why This Causes Issues:**
- If any unhandled exception occurs in `BtnStart_ClickAsync()`, it's not captured
- The exception becomes an "unobserved task exception" 
- Even with global exception handlers, the app can crash or behave unexpectedly

**Fix Applied:**
- Added a continuation to capture and log faulted tasks
- Attached the continuation to `TaskScheduler.FromCurrentSynchronizationContext()` to ensure UI thread execution

```csharp
private void BtnStart_Click(object sender, RoutedEventArgs e)
{
	// Use fire-and-forget with proper exception logging
	var task = BtnStart_ClickAsync();
	// Attach continuation to capture any unhandled exceptions
	task.ContinueWith(t =>
	{
		if (t.IsFaulted)
		{
			var ex = t.Exception?.GetBaseException() ?? t.Exception;
			CrashLogger.LogCrashAuto(ex ?? new Exception("Unknown error in BtnStart_ClickAsync"));
			AppendLog($"CRITICAL ERROR: Mining start failed - {ex?.Message}", "#F38BA8");
		}
	}, TaskScheduler.FromCurrentSynchronizationContext());
}
```

## Testing Recommendations

1. **Normal Start/Stop Cycle**
   - Click "Start Mining" and verify mining begins
   - Click "Stop Mining" and verify mining stops cleanly
   - Window should remain visible in all cases

2. **Error Scenarios** (should NOT crash the app)
   - Invalid wallet address format
   - Unreachable pool/daemon server
   - Missing daemon executable for solo mining
   - Invalid configuration parameters

3. **Resource Monitoring**
   - Verify no exception during resource monitoring background task
   - Check that metrics update smoothly during mining

## Files Modified
- `MainWindow.xaml.cs`
  - Modified `BtnStart_Click()` method (lines 156-168)
  - Modified `BtnStart_ClickAsync()` method (lines 162-227)

## Build Status
✅ **Build Successful** - 0 Warnings, 0 Errors

## Additional Notes
- All worker threads already had proper exception handling in place
- The crash was caused by improper async/await exception handling in the UI layer
- The fix ensures all exceptions are logged without terminating the application
