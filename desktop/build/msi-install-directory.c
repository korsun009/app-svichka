#define UNICODE
#define _UNICODE
#define WIN32_LEAN_AND_MEAN
#define _WIN32_MSI 500
#include <windows.h>
#include <msi.h>
#include <msiquery.h>
#include <shlobj.h>
#include <strsafe.h>
#include <wchar.h>

#define PATH_CAP 32768

static BOOL property(MSIHANDLE session, LPCWSTR id, LPWSTR result, DWORD length) {
    return MsiGetPropertyW(session, id, result, &length) == ERROR_SUCCESS && *result;
}

// Older packages do not set ARPINSTALLLOCATION. Their cached MSI records the
// component GUID for the application executable; Windows Installer owns its path.
static BOOL componentGuid(LPCWSTR cached, WCHAR result[39]) {
    MSIHANDLE db = 0, view = 0, row = 0;
    DWORD length = 39;
    BOOL found = FALSE;
    if (MsiOpenDatabaseW(cached, MSIDBOPEN_READONLY, &db) == ERROR_SUCCESS &&
        MsiDatabaseOpenViewW(db, L"SELECT `ComponentId` FROM `Component` WHERE `KeyPath` = 'mainExecutable'", &view) == ERROR_SUCCESS &&
        MsiViewExecute(view, 0) == ERROR_SUCCESS && MsiViewFetch(view, &row) == ERROR_SUCCESS) {
        found = MsiRecordGetStringW(row, 1, result, &length) == ERROR_SUCCESS && length == 38;
    }
    if (row) MsiCloseHandle(row);
    if (view) MsiCloseHandle(view);
    if (db) MsiCloseHandle(db);
    return found;
}

static BOOL previousDirectory(LPCWSTR product, MSIINSTALLCONTEXT context, WCHAR result[PATH_CAP]) {
    WCHAR cached[PATH_CAP], guid[39];
    DWORD length = PATH_CAP;
    if (MsiGetProductInfoExW(product, NULL, context, INSTALLPROPERTY_LOCALPACKAGE, cached, &length) != ERROR_SUCCESS ||
        !componentGuid(cached, guid)) return FALSE;
    length = PATH_CAP;
    if (MsiGetComponentPathExW(product, guid, NULL, context, result, &length) != INSTALLSTATE_LOCAL) return FALSE;
    WCHAR *slash = wcsrchr(result, L'\\');
    if (!slash) return FALSE;
    slash[1] = L'\0';
    return TRUE;
}

static BOOL installedDirectory(MSIHANDLE session, BOOL machine, WCHAR result[PATH_CAP]) {
    WCHAR upgrade[39], product[39];
    if (!property(session, L"UpgradeCode", upgrade, 39)) return FALSE;
    for (DWORD i = 0; MsiEnumRelatedProductsW(upgrade, 0, i, product) == ERROR_SUCCESS; ++i) {
        if (machine) {
            if (previousDirectory(product, MSIINSTALLCONTEXT_MACHINE, result)) return TRUE;
        } else if (previousDirectory(product, MSIINSTALLCONTEXT_USERUNMANAGED, result) ||
                   previousDirectory(product, MSIINSTALLCONTEXT_USERMANAGED, result)) return TRUE;
    }
    return FALSE;
}

static BOOL defaultDirectory(MSIHANDLE session, BOOL machine, WCHAR result[PATH_CAP]) {
    WCHAR name[MAX_PATH];
    PWSTR base = NULL;
    if (!property(session, L"ApplicationFolderName", name, MAX_PATH)) return FALSE;
    if (FAILED(SHGetKnownFolderPath(machine ? &FOLDERID_ProgramFiles : &FOLDERID_UserProgramFiles,
                                    KF_FLAG_DONT_VERIFY, NULL, &base))) return FALSE;
    HRESULT formatted = StringCchPrintfW(result, PATH_CAP, L"%s\\%s\\", base, name);
    CoTaskMemFree(base);
    return SUCCEEDED(formatted);
}

static void refreshLabels(MSIHANDLE session) {
    // All values come from the localized MSI tables. Refresh the confirmation
    // and welcome when the other installation context has a different product.
    static LPCWSTR const labels[][3] = {
        {L"SvUiWelcomeTitle", L"SvWelcome", L"SvUpgrade"}, {L"SvUiWelcomeBody", L"SvAbout", L"SvChanges"},
        {L"SvUiActionCaption", L"SvUiInstall", L"SvUiUpdate"}, {L"SvUiReadyCaption", L"SvUiReadyInstall", L"SvUiReadyUpdate"},
        {L"SvUiConfirmBody", L"SvUiConfirmInstall", L"SvUiConfirmUpdate"}, {L"SvUiProgressCaption", L"SvUiInstalling", L"SvUiUpdating"}
    };
    DWORD size = 0;
    WCHAR empty[1];
    MsiGetPropertyW(session, L"WIX_UPGRADE_DETECTED", empty, &size);
    BOOL upgrade = size > 0;
    for (size_t i = 0; i < ARRAYSIZE(labels); ++i) {
        WCHAR value[1024];
        if (property(session, labels[i][upgrade ? 2 : 1], value, ARRAYSIZE(value)))
            MsiSetPropertyW(session, labels[i][0], value);
    }
}

UINT __stdcall RestoreInstallDirectory(MSIHANDLE session) {
    WCHAR choice[64], last[64], target[PATH_CAP];
    if (!property(session, L"WixAppFolder", choice, 64)) return ERROR_SUCCESS;
    BOOL machine = wcscmp(choice, L"WixPerMachineFolder") == 0;
    if (!machine && wcscmp(choice, L"WixPerUserFolder") != 0) return ERROR_SUCCESS;
    refreshLabels(session);
    BOOL visited = property(session, L"SvPreviousDirectoryScope", last, 64);
    if (visited && wcscmp(last, choice) == 0) return ERROR_SUCCESS;
    if (visited) {
        DWORD length = PATH_CAP;
        if (MsiGetTargetPathW(session, L"APPLICATIONFOLDER", target, &length) == ERROR_SUCCESS)
            MsiSetPropertyW(session, wcscmp(last, L"WixPerMachineFolder") == 0 ? L"SvMachineChoice" : L"SvUserChoice", target);
    }
    BOOL found = property(session, machine ? L"SvMachineChoice" : L"SvUserChoice", target, PATH_CAP);
    if (!found && !visited) found = property(session, L"SvRequestedDirectory", target, PATH_CAP);
    if (!found) found = installedDirectory(session, machine, target);
    if (!found) found = defaultDirectory(session, machine, target);
    if (found && MsiSetTargetPathW(session, L"APPLICATIONFOLDER", target) == ERROR_SUCCESS)
        MsiSetPropertyW(session, L"SvPreviousDirectoryScope", choice);
    return ERROR_SUCCESS;
}
