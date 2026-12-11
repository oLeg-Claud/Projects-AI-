using AdonisUI.Controls;
using Core;
using HorizontDrilling.Models;
using HorizontDrilling.ViewModels;
using Microsoft.Win32;
using System.Windows;
using MessageBox = AdonisUI.Controls.MessageBox;

namespace HorizontDrilling.Views
{
    public partial class CreateVisitVD : AdonisWindow
    {
        public CreateVisitVD()
        {
            InitializeComponent();
            this.Owner = App.Current.MainWindow;
            SourceInitialized += (o, e) =>
            {
                MinimizeButton.Visibility = Visibility.Collapsed;
                MaximizeRestoreButton.Visibility = Visibility.Collapsed;
            };
        }
        private void btSave_Click(object sender, RoutedEventArgs e)
        {
            var vm = (CreateVisitVM)DataContext;
            var plan = vm.BuildPlan();
            switch (plan.Type)
            {
                case NewVisitType.AddVisit:
                    if (plan.VisitExists) VisitExistsDialog(plan.VisitFile);
                    break;
                case NewVisitType.SingleVisit:
                    if (plan.VisitExists) VisitExistsDialog(plan.VisitFile);
                    break;
                case NewVisitType.NewGroup:
                    if (plan.VisitExists && plan.GroupExists) AllExistsDialog(plan.GroupFile!, plan.VisitFile);
                    else if (plan.GroupExists) GroupExistsDialog(plan.GroupFile!);
                    else if (plan.VisitExists) VisitExistsDialog(plan.VisitFile);
                    break;
                default:
                    break;
            }

            DialogResult = true;
            Close();
        }

        private void GroupExistsDialog(string groupFullFile)
        {
            if (MessageBox.Show(string.Format(Properties.Resources.dlgGroupExists.Replace("\\n", "\n"), groupFullFile),
                Properties.Resources.wFileSaveDialogTitle,
                AdonisUI.Controls.MessageBoxButton.OKCancel,
                AdonisUI.Controls.MessageBoxImage.Question) == AdonisUI.Controls.MessageBoxResult.Cancel) throw new CancelDialogException();
        }

        private void AllExistsDialog(string groupFullFile, string visitFullFile)
        {
            if (MessageBox.Show(string.Format(Properties.Resources.dlgVisGrpExisis.Replace("\\n", "\n"), groupFullFile, visitFullFile),
                Properties.Resources.wFileSaveDialogTitle,
                AdonisUI.Controls.MessageBoxButton.OKCancel,
                AdonisUI.Controls.MessageBoxImage.Question) == AdonisUI.Controls.MessageBoxResult.Cancel) throw new CancelDialogException();
        }

        private void VisitExistsDialog(string visitFullFile)
        {
            if(MessageBox.Show(string.Format(Properties.Resources.dlgVisitExisis.Replace("\\n", "\n"), visitFullFile),
                Properties.Resources.wFileSaveDialogTitle,
                AdonisUI.Controls.MessageBoxButton.OKCancel,
                AdonisUI.Controls.MessageBoxImage.Question) == AdonisUI.Controls.MessageBoxResult.Cancel) throw new CancelDialogException();
        }

        private void btCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void btNewPath_Click(object sender, RoutedEventArgs e)
        {
            var f = new OpenFolderDialog();
            if (f.ShowDialog() == true)
            {
                bxPath.Text = f.FolderName;

                ((CreateVisitVM)DataContext).UpdateWorkFolders(f.FolderName);

            }
        }

        private void btRemovePath_Click(object sender, RoutedEventArgs e)
        {
            ((CreateVisitVM)DataContext).RemoveWorkFolder();
        }

    }
}
