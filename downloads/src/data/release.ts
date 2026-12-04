export interface DesktopRelease {
  status: 'unavailable' | 'available';
  version: string;
  requirements: null;
  downloadUrl: string;
  sizeBytes: number;
  sha256: string;
}

// A URL está preparada; o portal só exibe o link após autorização explícita.
export const desktopRelease: DesktopRelease = {
  status: 'available',
  version: '1.0.3+4',
  requirements: null,
  downloadUrl: 'https://avelri-gestao-downloads.pages.dev/updates/production/installers/AvelriGestao-Production-1.0.3+4-702aeae1.exe',
  sizeBytes: 70013361,
  sha256: 'A32997FA46E44E846FF559BC8DE5878C29B4E1FFB4C802F6EEC1EAC3E81CC3CE',
};
