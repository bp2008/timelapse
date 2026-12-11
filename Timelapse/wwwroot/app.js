// Entry point: "/" shows the camera overview, "/{cameraId}" the camera viewer.
import { showOverview } from './overview.js';
import { showViewer } from './viewer.js';

const root = document.getElementById('app');
const path = location.pathname.replace(/\/+$/, '');
if (path === '')
	showOverview(root);
else if (/^\/[a-z0-9]{1,64}$/.test(path))
	showViewer(root, path.substring(1));
else
	location.replace('/');
