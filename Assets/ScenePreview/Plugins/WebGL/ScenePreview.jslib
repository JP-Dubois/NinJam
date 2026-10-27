// ScenePreviewPlayer's way back to the page: a `scene-preview` window event per report.
mergeInto(LibraryManager.library, {
  ScenePreview_Report: function (json) {
    window.dispatchEvent(new CustomEvent('scene-preview', { detail: JSON.parse(UTF8ToString(json)) }));
  },
});
