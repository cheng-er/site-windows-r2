using System.Windows;
using Microsoft.Win32;
using SiteWindows.App.Views.Dialogs;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

/// <summary>工程进度页的桌面交互边界；数据库写入仍只由 Core 接口负责。</summary>
public interface IProgressPageInteraction
{
    bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node);
    bool ConfirmDelete(ProgressNode node);
    bool ConfirmYearlyPlanReplace(int existingNodeCount);
    bool ConfirmYearlyPlanReplace(ProgressImportImpact impact);
    string? PickYearlyPlanJson();
    void ShowImportResult(ProgressImportResult result);
}

public sealed class ProgressPageInteraction : IProgressPageInteraction
{
    public bool ShowNodeEditor(IProgressNodeWriter writer, ProgressNode? node) =>
        ProgressNodeEditDialog.Show(writer, node);

    public bool ConfirmDelete(ProgressNode node)
    {
        var result = MessageBox.Show(
            $"确定删除工程节点“{node.Title}”吗？\n\n删除后会写入同步墓碑。",
            "删除工程节点",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    public bool ConfirmYearlyPlanReplace(int existingNodeCount)
        => ProgressImportConfirmDialog.Show(existingNodeCount);

    public bool ConfirmYearlyPlanReplace(ProgressImportImpact impact) =>
        ProgressImportConfirmDialog.Show(impact);

    public string? PickYearlyPlanJson()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择年度计划 工程进度.json",
            Filter = "工程进度 JSON|工程进度.json|JSON 文件|*.json",
            FileName = "工程进度.json",
            CheckFileExists = true,
            Multiselect = false,
        };
        return dialog.ShowDialog(Application.Current?.MainWindow) == true
            ? dialog.FileName
            : null;
    }

    public void ShowImportResult(ProgressImportResult result)
        => ProgressImportResultDialog.Show(result);
}
