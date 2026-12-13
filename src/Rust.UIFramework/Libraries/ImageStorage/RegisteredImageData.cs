using System.Collections.Generic;
using System.Linq;
using Oxide.Ext.UiFramework.Constants;
using Oxide.Ext.UiFramework.Enums;
using Oxide.Ext.UiFramework.Extensions;
using Oxide.Ext.UiFramework.Guards;
using Oxide.Ext.UiFramework.Plugins;
using Oxide.Ext.UiFramework.Types;

namespace Oxide.Ext.UiFramework.Libraries;

internal class RegisteredImageData : ISingleton
{
    private readonly Dictionary<PluginId, List<RegisterImageRequest>> _pluginImages = [];
    private readonly Dictionary<string, DownloadImageRequestHandler> _urlRequests = [];
    private readonly HashSet<PluginId> _completedPlugins = [];
    private readonly object _sync = new();

    private RegisteredImageData() { }

    private void AddPluginImageRequest(PluginId id, RegisterImageRequest request)
    {
        lock (_sync)
        {
            // Only the first batch is passed to OnUiPluginImagesCompleted.
            if (_completedPlugins.Contains(id))
            {
                return;
            }

            if (!_pluginImages.TryGetValue(id, out List<RegisterImageRequest> requests))
            {
                _pluginImages.Add(id, requests = []);
            }
            requests.Add(request);
        }
    }

    /// <summary>
    /// Adds a new download request to the queue if it doesn't already exist or hasn't failed too many times
    /// </summary>
    /// <param name="pluginId">The plugin ID associated with the request</param>
    /// <param name="name">The name for the downloaded image</param>
    /// <param name="url">The URL to download the image from</param>
    /// <param name="options"></param>
    /// <returns>True if the request was added, false if it already existed or failed too many times</returns>
    internal DownloadImageRequest AddRequest(PluginId pluginId, string name, string url, RegisterImageOptions options)
    {
        Guard.IsValid(pluginId);
        Guard.IsNotNullOrEmpty(name);
        Guard.IsNotNullOrEmpty(url);
        Guard.IsNotNull(options);

        DownloadImageRequest request;
        DownloadImageRequestHandler handler;
        lock (_sync)
        {
            bool pending = _urlRequests.TryGetValue(url, out handler);
            if (!pending)
            {
                handler = new DownloadImageRequestHandler(pluginId, url);
                handler.State.OnDownloadQueued();
                _urlRequests.Add(url, handler);
            }

            request = new DownloadImageRequest(pluginId, name, options, handler);
            AddPluginImageRequest(pluginId, request);
            handler.AddRequest(request);
            if (pending)
            {
                return request;
            }
        }

        Singleton<ImageDownloadHandler>.Instance.Enqueue(handler);
        return request;
    }

    internal RegisterImageRequest AddRequest(PluginId pluginId, string name, byte[] image, RegisterImageOptions options)
    {
        Guard.IsValid(pluginId);
        Guard.IsNotNullOrEmpty(name);
        Guard.IsNotNullOrEmpty(image);
        Guard.IsNotNull(options);

        RegisterImageRequestHandler handler = new(pluginId, image);
        RegisterImageRequest request = new(pluginId, name, options, handler);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        Singleton<DefaultImageProcessor>.Instance.Enqueue(handler);
        return request;
    }

    internal DownloadImageRequest AddExistingImageRequest(PluginId pluginId, string name, string url, byte[] image, ImageId imageId, RegisterImageOptions options)
    {
        Guard.IsValid(pluginId);
        Guard.IsNotNullOrEmpty(name);
        Guard.IsNotNullOrEmpty(url);
        Guard.IsValid(imageId);
        Guard.IsNotNull(options);

        DownloadImageRequestHandler handler = new(pluginId, url, imageId);
        DownloadImageRequest request = new(pluginId, name, options, handler);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        handler.OnDownloadComplete(image);
        Singleton<DefaultImageProcessor>.Instance.Enqueue(handler);
        return request;
    }

    internal RegisterImageRequest AddExistingImageRequest(PluginId pluginId, string name, byte[] image, ImageId imageId, RegisterImageOptions options)
    {
        Guard.IsValid(pluginId);
        Guard.IsNotNullOrEmpty(name);
        Guard.IsValid(imageId);
        Guard.IsNotNull(options);

        RegisterImageRequestHandler handler = new(pluginId, image, imageId);
        RegisterImageRequest request = new(pluginId, name, options, handler);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        Singleton<DefaultImageProcessor>.Instance.Enqueue(handler);
        return request;
    }

    internal BorderRadiusRequest AddRequest(PluginId pluginId, BorderRadiusData data, RegisterImageOptions options)
    {
        string name = data.ToName();
        BorderRadiusRequestHandler handler = new(pluginId, name, data);
        BorderRadiusRequest request = new(pluginId, name, handler, options);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        Singleton<BorderRadiusHandler>.Instance.Enqueue(handler);
        return request;
    }

    internal RegisterImageRequest AddRequest(PluginId pluginId, byte[] image, BorderRadiusData data, RegisterImageOptions options)
    {
        string name = data.ToName();
        RegisterImageRequestHandler handler = new(pluginId, image);
        RegisterImageRequest request = new(pluginId, name, options, handler);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        handler.AddModifier(new BorderRadiusImageModifier(handler, data));
        Singleton<BorderRadiusImageHandler>.Instance.Enqueue(handler);
        return request;
    }

    internal DownloadImageRequest AddRequest(PluginId pluginId, string url, BorderRadiusData data, RegisterImageOptions options)
    {
        DownloadImageRequest request = AddRequest(pluginId, data.ToName(), url, options);
        request.WithBorderRadius(data);
        return request;
    }

    internal RegisterImageRequest CreateFailed(PluginId pluginId, string name, RegisterImageOptions options)
    {
        RegisterImageRequestHandler handler = new(pluginId, null);
        RegisterImageRequest request = new(pluginId, name, options, handler);
        handler.AddRequest(request);
        AddPluginImageRequest(pluginId, request);
        handler.Failed(new RegisteredFailedException(RegisterImageErrorCode.ImageNotFound));
        return request;
    }

    public void StopTrackingDownload(RegisterImageRequestHandler handler)
    {
        if (handler is DownloadImageRequestHandler download)
        {
            lock (_sync)
            {
                if (_urlRequests.TryGetValue(download.Url, out var current) && current == handler)
                {
                    _urlRequests.Remove(download.Url);
                }
            }
        }
    }

    public void OnPluginImageRegistrationCompleted(RegisterImageRequestHandler handler)
    {
        StopTrackingDownload(handler);
        foreach (RegisterImageRequest request in handler.Requests)
        {
            PluginId id = request.PluginId;
            id.CallHook(handler.Step == ProcessStep.Completed ? UiFrameworkHooks.OnUiPluginImageRegistered : UiFrameworkHooks.OnUiPluginImageRegistrationFailed, request);
            List<RegisterImageRequest> requests;
            lock (_sync)
            {
                if (!_pluginImages.TryGetValue(id, out requests) || !requests.All(r => r.Step is ProcessStep.Completed or ProcessStep.Failed))
                {
                    continue;
                }

                _pluginImages.Remove(id);
                _completedPlugins.Add(id);
            }

            id.CallHook(UiFrameworkHooks.OnUiPluginImagesCompleted,
                requests.Where(r => r.Step == ProcessStep.Completed).ToArray<IRegisterImageRequest>(),
                requests.Where(r => r.Step == ProcessStep.Failed).ToArray<IRegisterImageRequest>());
        }
        handler.Requests.Clear();
    }

    internal bool IsDownloading(string url)
    {
        lock (_sync)
        {
            return _urlRequests.TryGetValue(url, out var handler) && handler.State.IsDownloading;
        }
    }
}
