import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import fs from 'fs';
import path from 'path';
import {defineConfig} from 'vite';

export default defineConfig(() => {
  return {
    publicDir: false,
    plugins: [
      react(),
      tailwindcss(),
      // Serves /latest/* in dev and copies src/assets + latest/ into dist/ in production builds.
      {
        name: 'serve-and-copy-latest-assets',
        configureServer(server) {
          server.middlewares.use('/latest', (req, res, next) => {
            const rel = decodeURIComponent((req.url ?? '/').split('?')[0]).replace(/^\/+/, '');
            const latestRoot = path.resolve(__dirname, 'latest');
            const target = path.resolve(latestRoot, rel);
            if (!target.startsWith(latestRoot + path.sep) || !fs.existsSync(target) || fs.statSync(target).isDirectory()) {
              return next();
            }
            const ext = path.extname(target).toLowerCase();
            const mime =
              ext === '.png'
                ? 'image/png'
                : ext === '.json'
                  ? 'application/json'
                  : ext === '.zip'
                    ? 'application/zip'
                    : 'application/octet-stream';
            res.setHeader('Content-Type', mime);
            fs.createReadStream(target).pipe(res);
          });
        },
        closeBundle(error?: Error): void {
          if (error) {
            return;
          }
          const distDir = path.resolve(__dirname, 'dist');
          const srcAssets = path.resolve(__dirname, 'src/assets');
          const distAssets = path.resolve(distDir, 'src/assets');
          if (fs.existsSync(distDir) && fs.existsSync(srcAssets)) {
            fs.cpSync(srcAssets, distAssets, {recursive: true, force: true});
          }
          const latestDir = path.resolve(__dirname, 'latest');
          const distLatest = path.resolve(distDir, 'latest');
          if (fs.existsSync(distDir) && fs.existsSync(latestDir)) {
            fs.cpSync(latestDir, distLatest, {recursive: true, force: true});
          }
        },
      },
    ],
    resolve: {
      alias: {
        '@': path.resolve(__dirname, '.'),
      },
    },
    server: {
      // HMR is disabled in AI Studio via DISABLE_HMR env var.
      // Do not modify—file watching is disabled to prevent flickering during agent edits.
      hmr: process.env.DISABLE_HMR !== 'true',
      // Disable file watching when DISABLE_HMR is true to save CPU during agent edits.
      watch: process.env.DISABLE_HMR === 'true' ? null : {},
    },
  };
});
