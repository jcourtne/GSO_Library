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

export const publicApi = {
  getSeason: (token: string, password?: string) =>
    apiClient.get<SeasonPublicData>(`/public/seasons/${token}`, {
      headers: password ? { 'X-Share-Password': password } : undefined,
    }).then((r) => r.data),

  // Builds (or warms) the zip and returns a short-lived token that authorizes the download link.
  prepareDownload: async (token: string, section: DownloadSection | null, password?: string, arrangementId?: number | null): Promise<string> => {
    const params = buildDownloadParams(section, arrangementId);
    const qs = params.size ? `?${params}` : '';
    const response = await fetch(`/api/public/seasons/${token}/prepare-download${qs}`, {
      method: 'POST',
      headers: password ? { 'X-Share-Password': password } : {},
    });
    if (!response.ok) throw new Error('Preparation failed');
    const body = (await response.json()) as { downloadToken: string };
    return body.downloadToken;
  },

  // Hands the download to the browser's download manager rather than buffering it in memory,
  // so large zips get native progress, resume, and clear failure reasons.
  startDownload: (token: string, section: DownloadSection | null, downloadToken: string, arrangementId?: number | null) => {
    const params = buildDownloadParams(section, arrangementId);
    params.set('dt', downloadToken);
    const a = document.createElement('a');
    a.href = `/api/public/seasons/${token}/download?${params}`;
    a.download = '';
    document.body.appendChild(a);
    a.click();
    a.remove();
  },
};
