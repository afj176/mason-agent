// Files read_file turns into something a model can take (docs/design/harness-parity.md §13): images, PDFs and
// Jupyter notebooks.
#pragma once
#include "util.hpp"

namespace mason::documents {

/// "image", "pdf", "notebook", or empty for any other file (read as text).
std::string kind_of(const std::string& path);
/// An image as a data: address.
std::string data_url(const std::string& path, const std::string& bytes);
/// A PDF's text, from pdftotext when it is installed. Throws Error saying what to install otherwise.
std::string pdf_text(const std::string& file, const std::string& project, const CancelToken& cancel);
/// A notebook's cells as text: each cell's kind, its source, and the text of its outputs.
std::string notebook_text(const std::string& bytes);

}  // namespace mason::documents
