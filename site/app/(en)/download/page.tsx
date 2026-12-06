import { DownloadPage, metadataFor } from '@/components/pages/DownloadPage';

export const generateMetadata = () => metadataFor('en');

export default function Page() {
  return <DownloadPage locale="en" />;
}
