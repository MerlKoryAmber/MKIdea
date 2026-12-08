using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LinuxOps.Models;

namespace LinuxOps.ViewModels;

/// <summary>Inventory: дерево хостов Linux, vCenter и хостов Windows с папками. Выделение и «куда добавлять» даёт дерево.</summary>
public partial class InventoryViewModel : ObservableObject
{
    public InventoryViewModel(AppSession session) => Session = session;

    public AppSession Session { get; }

    public Func<Window?>? Owner { get; set; }

    /// <summary>Выделенный узел дерева (папка или ресурс).</summary>
    public TreeNode? Selected { get; set; }

    /// <summary>Папка для новых ресурсов: выделенная папка или папка выделенного ресурса.</summary>
    public HostFolder? TargetFolder { get; set; }

    [RelayCommand]
    private void AddHost() => HostDialogs.TryAdd(OwnerWin(), Session, TargetFolder?.Id);

    [RelayCommand]
    private void AddVCenter() => HostDialogs.TryAddVCenter(OwnerWin(), Session, TargetFolder?.Id);

    [RelayCommand]
    private void AddWindows() => HostDialogs.TryAddWindows(OwnerWin(), Session, TargetFolder?.Id);

    [RelayCommand]
    private void AddFolder() => HostDialogs.TryAddFolder(OwnerWin(), Session, TargetFolder?.Id);

    [RelayCommand]
    private void Edit()
    {
        switch (Selected)
        {
            case ItemNode i:
                HostDialogs.TryEdit(OwnerWin(), Session, i.Item);
                break;
            case FolderNode f:
                HostDialogs.TryRenameFolder(OwnerWin(), Session, f.Folder);
                break;
            default:
                AppDialog.Info(OwnerWin(), "Выделите хост, vCenter, хост Windows или папку.");
                break;
        }
    }

    [RelayCommand]
    private void Duplicate()
    {
        if (Selected is ItemNode i) HostDialogs.TryDuplicate(OwnerWin(), Session, i.Item);
        else AppDialog.Info(OwnerWin(), Selected is FolderNode ? "Папку дублировать нельзя — выделите ресурс." : "Выделите хост, vCenter или хост Windows.");
    }

    [RelayCommand]
    private void Remove()
    {
        switch (Selected)
        {
            case ItemNode i:
                HostDialogs.TryRemove(OwnerWin(), Session, i.Item);
                break;
            case FolderNode f:
                HostDialogs.TryRemoveFolder(OwnerWin(), Session, f.Folder);
                break;
        }
    }

    [RelayCommand]
    private void OpenNetConfig()
    {
        if (Selected is ItemNode { Item: HostConfig h } && h.IsNetwork)
            HostDialogs.OpenNetConfig(OwnerWin(), h);
        else
            AppDialog.Info(OwnerWin(), "Выделите сетевое устройство.");
    }

    [RelayCommand]
    private async Task SnapNetFolder()
    {
        if (Selected is FolderNode f)
            await HostDialogs.SnapNetFolderAsync(OwnerWin(), Session, f.Folder);
        else if (Selected is ItemNode { Item: HostConfig { IsNetwork: true } net })
            await HostDialogs.SnapNetHostsAsync(OwnerWin(), [net], $"«{net.Title}»"); // на устройстве — только оно, папки может и не быть
        else if (Selected is ItemNode { Item: HostConfig h } && !string.IsNullOrEmpty(h.FolderId)
                 && Session.Folders.FirstOrDefault(x => x.Id == h.FolderId) is { } folder)
            await HostDialogs.SnapNetFolderAsync(OwnerWin(), Session, folder);
        else
            AppDialog.Info(OwnerWin(), "Выделите сетевое устройство или папку (снимки — по всем сетевым устройствам в ней и во вложенных).");
    }

    private Window OwnerWin() => Owner?.Invoke() ?? Application.Current.MainWindow!;
}
