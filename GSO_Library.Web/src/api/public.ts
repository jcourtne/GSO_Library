import apiClient from './client';
import type { SeasonPublicData, DownloadSection } from '../types/public';

function buildDownloadParams(section: DownloadSection | null, arrangementId?: number | null): URLSearchParams {
  const params = new URLSearchParams();
  if (section?.scorePartType) params.set('scorePartType', section.scorePartType);
  if (section?.instrumentId != null) params.set('instrumentId', String(section.instrumentId));
  if (section?.familyId != null && !section.scorePartType && section.instrumentId == null)
    params.set('familyId', String(section.familyId));
  if (arrangementId != null) params.set('arrangementId', String(arrangementId));
  return params;
}

function downloadUrl(token: string, section: DownloadSection | null, arrangementId?: number | null): string {
  const params = buildDownloadParams(section, arrangementId);
  const qs = params.size ? `?${params}` : '';
  return `/api/public/seasons/${token}/download${qs}`;
}

export const publicApi = {
  getSeason: (token: string, password?: string) =>
    apiClient.get<SeasonPublicData>(`/public/seasons/${token}`, {
      headers: password ? { 'X-Share-Password': password } : undefined,
    }).then((r) => r.data),

  // Builds (or warms) the zip. The response sets a short-lived HttpOnly cookie, scoped to this
  // season, that authorizes the plain-link download in place of the password header.
  prepareDownload: async (token: string, section: DownloadSection | null, password?: string, arrangementId?: number | null): Promise<void> => {
    const params = buildDownloadParams(section, arrangementId);
    const qs = params.size ? `?${params}` : '';
    const response = await fetch(`/api/public/seasons/${token}/prepare-download${qs}`, {
      method: 'POST',
      headers: password ? { 'X-Share-Password': password } : {},
    });
    if (!response.ok) throw new Error('Preparation failed');
  },

  // Confirms auth and zip availability before the handoff, so failures surface in the page
  // rather than only in the browser's download manager.
  verifyDownload: async (token: string, section: DownloadSection | null, arrangementId?: number | null): Promise<void> => {
    const response = await fetch(downloadUrl(token, section, arrangementId), { method: 'HEAD' });
    if (!response.ok) throw new Error('Download unavailable');
  },

  // Hands the download to the browser's download manager rather than buffering it in memory,
  // so large zips get native progress, resume, and clear failure reasons.
  startDownload: (token: string, section: DownloadSection | null, arrangementId?: number | null) => {
    const a = document.createElement('a');
    a.href = downloadUrl(token, section, arrangementId);
    a.download = '';
    document.body.appendChild(a);
    a.click();
    a.remove();
  },
};
