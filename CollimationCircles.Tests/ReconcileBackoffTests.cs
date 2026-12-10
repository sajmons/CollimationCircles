using System.Net;
using System.Reflection;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;

namespace CollimationCircles.Tests;

public class ReconcileBackoffTests
{
    [Fact]
    public async Task Reconcile_DoesNotRepeatDisconnectThatTheServerRefuses()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var handler = new RefusingHandler();
            using var http = new HttpClient(handler);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()))
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var selected = CreateCamera(1);
            var refusing = CreateCamera(2);
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.CameraList.Add(selected);
                viewModel.CameraList.Add(refusing);
                viewModel.SelectedCamera = selected;
                var reconcile = typeof(StreamViewModel).GetMethod("ReconcileConnectedDevicesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                int puts = handler.Puts;
                Assert.True(puts > 0);
                Assert.Equal(["AlpacaDeviceDisconnectRefused"], notifications.Errors);

                viewModel.ReconcileRetryDelay = TimeSpan.Zero;
                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(puts, handler.Puts);
                Assert.Single(notifications.Errors);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Reconcile_RetriesOtherDisconnectFailuresOnlyAfterTheDelay()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var handler = new RefusingHandler { FailPut = true };
            using var http = new HttpClient(handler);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()))
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var selected = CreateCamera(1);
            var failing = CreateCamera(2);
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.CameraList.Add(selected);
                viewModel.CameraList.Add(failing);
                viewModel.SelectedCamera = selected;
                var reconcile = typeof(StreamViewModel).GetMethod("ReconcileConnectedDevicesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                int puts = handler.Puts;
                Assert.True(puts > 0);

                failing.ConnectionStatus = true;
                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(puts, handler.Puts);

                viewModel.ReconcileRetryDelay = TimeSpan.Zero;
                failing.ConnectionStatus = true;
                await ((Task)reconcile.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(handler.Puts > puts);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectingAnotherCamera_IsNotBlockedByACameraTheServerKeepsConnected()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var handler = new RefusingHandler();
            using var http = new HttpClient(handler);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()))
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var held = CreateCamera(1);
            var other = CreateCamera(2);
            other.ConnectionStatus = false;
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.CameraList.Add(held);
                viewModel.CameraList.Add(other);
                viewModel.SelectedCamera = held;

                await viewModel.ConnectDeviceCommand.ExecuteAsync(other);

                Assert.True(other.IsConnected);
                Assert.Same(other, viewModel.SelectedCamera);
                Assert.DoesNotContain("DeviceGroupConflict", notifications.Errors);
                Assert.Contains("AlpacaDeviceDisconnectRefused", notifications.Errors);

                int puts = handler.Puts;
                await viewModel.DisconnectDeviceCommand.ExecuteAsync(other);
                await viewModel.ConnectDeviceCommand.ExecuteAsync(other);
                Assert.DoesNotContain("DeviceGroupConflict", notifications.Errors);
                Assert.True(handler.Puts >= puts);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private static Camera CreateCamera(int number) => new()
    {
        ServerAddress = AlpacaServerTestExtensions.TestServerAddress,
        ServerPort = AlpacaServerTestExtensions.TestServerPort,
        APIType = APIType.Alpaca,
        DeviceNumber = number,
        ConnectionStatus = true
    };

    private sealed class RefusingHandler : HttpMessageHandler
    {
        private int puts;

        public int Puts => Volatile.Read(ref puts);

        public bool FailPut { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put) Interlocked.Increment(ref puts);
            if (FailPut && request.Method == HttpMethod.Put) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            string body = request.Method == HttpMethod.Put ? "{\"ErrorNumber\":0}" : "{\"ErrorNumber\":0,\"Value\":true}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
