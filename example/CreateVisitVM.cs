using CommunityToolkit.Mvvm.ComponentModel;
using Core;
using HorizontDrilling.Models;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;

namespace HorizontDrilling.ViewModels
{
    public partial class CreateVisitVM: VMBase
    {
        private void UpdateFullPath()
        {
            ApplyPlanPreview(BuildPlanCore());
        }
        private bool BlockChangeGroupFile;
        private bool _isChangingVisitMode;

        private void SetVisitMode(NewVisitType visitType)
        {
            if (_isChangingVisitMode) return;

            _isChangingVisitMode = true;
            try
            {
                VisitType = visitType;
                VisitOnlySelected = visitType == NewVisitType.SingleVisit;
                CurrentGroupSelected = visitType == NewVisitType.AddVisit;
                NewGroupSelected = visitType == NewVisitType.NewGroup;
            }
            finally
            {
                _isChangingVisitMode = false;
            }
        }

        //Validation
        void DoPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_isChangingVisitMode) return;

            if (e.PropertyName == nameof(GroupFile))
            {
                UpdateFullPath();
            }
            else if (e.PropertyName == nameof(RootDir))
            {
                UpdateFullPath();
            }
            else if (e.PropertyName == nameof(VisitOnlySelected))
            {
                if (VisitOnlySelected)
                {
                    BlockChangeGroupFile = false;
                    SetVisitMode(NewVisitType.SingleVisit);
                }
                UpdateFullPath();
            }
            else if (e.PropertyName == nameof(VisitFile))
            {
                UpdateFullPath();
            }
            else if (e.PropertyName == nameof(NewGroupSelected) || e.PropertyName == nameof(CbIsChecked))
            {
                if (NewGroupSelected)
                {
                    BlockChangeGroupFile = false;
                    SetVisitMode(NewVisitType.NewGroup);
                    if (string.IsNullOrWhiteSpace(GroupFile)
                        || string.Equals(GroupFile, VisitFile, StringComparison.OrdinalIgnoreCase)
                        || GroupFile.StartsWith("Visit", StringComparison.OrdinalIgnoreCase))
                    {
                        GroupFile = DefaultGroupFileName();
                    }
                }
                UpdateFullPath();
            }
            else if (e.PropertyName == nameof(CurrentGroupSelected))
            {
                if (CurrentGroupSelected)
                {
                    SetVisitMode(NewVisitType.AddVisit);
                    GroupFile = ProjectWorkspaceSettings.GroupName;
                    BlockChangeGroupFile = true;
                    CbIsChecked = ProjectWorkspaceSettings.CurrentGroupSameDirectory;
                    RootDir = ProjectWorkspaceSettings.RootDir;
                }
                else BlockChangeGroupFile = false;
                UpdateFullPath();
            }
        }
        public CreateVisitVM()
        {
            PropertyChanged += DoPropertyChanged;
            VisitFile = DefaultVisitFileName();
            GroupFile = DefaultGroupFileName();
            RootDir = ProjectWorkspaceSettings.InitialDirectory;
            CurrGroupIsEnable = ProjectWorkspaceSettings.CurrentRootIsGroup;
        }

        private static string DefaultVisitFileName() => "Visit" + DateTime.Now.ToString(" dd-MM-yy");

        private static string DefaultGroupFileName() => "Group" + DateTime.Now.ToString(" dd-MM-yy");

        public StringCollection WorkDirs => ProjectWorkspaceSettings.WorkDirs;

        [ObservableProperty]
        private string _visitFile = string.Empty;

        [ObservableProperty]
        private string _rootDir = string.Empty;

        private string _groupFile = string.Empty;
        public string GroupFile
        {
            get => _groupFile;
            set
            {
                if (BlockChangeGroupFile) return;
                SetProperty(ref _groupFile, value);
            }
        }

        [ObservableProperty]
        private string _fullPath = string.Empty;

        [ObservableProperty]
        private bool _visitOnlySelected = true;

        [ObservableProperty]
        private bool _currentGroupSelected;

        [ObservableProperty]
        private bool _currGroupIsEnable;

        [ObservableProperty]
        private bool _newGroupSelected;

        [ObservableProperty]
        private bool _cbIsChecked = true;

        [ObservableProperty]
        private bool _warnCatVisible = false;

        [ObservableProperty]
        private string _warningMessage = Properties.Resources.lblWrnCatNotEmpty;

        public string VisitFullFile { get; set; } = string.Empty;
        public string GroupFullFile { get; set; } = string.Empty;
        public bool VisitExists { get; set; }
        public bool GroupExists { get; set; }
        public NewVisitType VisitType { get; set; } = NewVisitType.SingleVisit;

        public void UpdateWorkFolders(string NewFolder)
        {
            ProjectWorkspaceSettings.AddWorkDir(NewFolder);
            OnPropertyChanged(nameof(WorkDirs));
        }

        public void RemoveWorkFolder()
        {
            RootDir = ProjectWorkspaceSettings.RemoveWorkDir(RootDir);
            OnPropertyChanged(nameof(WorkDirs));
            UpdateFullPath();
        }

        public VisitCreationRequest BuildRequest()
        {
            return new VisitCreationRequest(
                VisitType,
                RootDir,
                VisitFile,
                string.IsNullOrWhiteSpace(GroupFile) ? null : GroupFile,
                CbIsChecked);
        }

        public VisitCreationPlan BuildPlan()
        {
            var plan = BuildPlanCore();
            ApplyPlan(plan);
            return plan;
        }

        private VisitCreationPlan BuildPlanCore()
        {
            var request = BuildRequest();
            var groupName = request.GroupName ?? request.VisitName;
            string visitFile;
            string? groupFile = null;

            switch (request.Type)
            {
                case NewVisitType.AddVisit:
                    if (request.SameDirectory)
                    {
                        visitFile = Path.Combine(request.RootDirectory, groupName, request.VisitName + ".vst");
                        groupFile = Path.Combine(request.RootDirectory, groupName, groupName + ".vstgrp");
                    }
                    else
                    {
                        visitFile = Path.Combine(request.RootDirectory, groupName, request.VisitName, request.VisitName + ".vst");
                        groupFile = Path.Combine(request.RootDirectory, groupName, groupName + ".vstgrp");
                    }
                    break;
                case NewVisitType.SingleVisit:
                    visitFile = Path.Combine(request.RootDirectory, request.VisitName, request.VisitName + ".vst");
                    break;
                case NewVisitType.NewGroup:
                    if (request.SameDirectory)
                    {
                        visitFile = Path.Combine(request.RootDirectory, groupName, request.VisitName + ".vst");
                        groupFile = Path.Combine(request.RootDirectory, groupName, groupName + ".vstgrp");
                    }
                    else
                    {
                        visitFile = Path.Combine(request.RootDirectory, groupName, request.VisitName, request.VisitName + ".vst");
                        groupFile = Path.Combine(request.RootDirectory, groupName, groupName + ".vstgrp");
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported visit creation type: {request.Type}");
            }

            return new VisitCreationPlan(
                request.Type,
                request.VisitName,
                request.RootDirectory,
                request.Type == NewVisitType.SingleVisit ? null : groupName,
                request.SameDirectory,
                visitFile,
                groupFile,
                File.Exists(visitFile),
                groupFile != null && File.Exists(groupFile));
        }

        public void UpdateFileNames()
        {
            BuildPlan();
        }

        private void ApplyPlan(VisitCreationPlan plan)
        {
            VisitFullFile = plan.VisitFile;
            GroupFullFile = plan.GroupFile ?? string.Empty;
            VisitExists = plan.VisitExists;
            GroupExists = plan.GroupExists;
            ApplyPlanPreview(plan);
        }

        private void ApplyPlanPreview(VisitCreationPlan plan)
        {
            FullPath = GetVisitDirectory(plan);
            WarnCatVisible = IsTargetOccupied(plan);
            WarningMessage = IsSameDirectoryVisitFileCheck(plan)
                ? Properties.Resources.lblWrnFileExists
                : Properties.Resources.lblWrnCatNotEmpty;
        }

        private static string GetVisitDirectory(VisitCreationPlan plan) =>
            Path.GetDirectoryName(plan.VisitFile) ?? plan.RootDirectory;

        private static bool IsTargetOccupied(VisitCreationPlan plan)
        {
            if (IsSameDirectoryVisitFileCheck(plan))
                return File.Exists(plan.VisitFile);

            var visitDirectory = GetVisitDirectory(plan);
            return Directory.Exists(visitDirectory)
                && (Directory.GetFiles(visitDirectory).Length > 0 || Directory.GetDirectories(visitDirectory).Length > 0);
        }

        private static bool IsSameDirectoryVisitFileCheck(VisitCreationPlan plan) =>
            plan.Type != NewVisitType.SingleVisit && plan.SameDirectory;
    }
}
