using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Shared.Entities;

namespace KindleMate2.Domain.Interfaces.KM2DB {
    public interface IClippingRepository {
        List<BookNameMapping> GetBookNameMappings(bool allowMissingTable = false);

        /// <summary>补充来源映射并在同一事务中更新已有标注名称；相同来源键不覆盖目标库记录。</summary>
        void ImportBookNameMappings(IEnumerable<BookNameMapping> mappings, IEnumerable<Clipping>? renamedClippings = null);

        bool RenameBook(string oldName, string newName, string newAuthor);

        void ClearBookNameMappings();

        Clipping? GetByKey(string key);

        Clipping? GetByKeyAndContent(string key, string content);

        List<Clipping> GetByBookNameAndPageNumber(string bookname, int pagenumber);

        List<Clipping> GetByBookNameAndPageNumberAndBriefType(string bookname, int pagenumber, BriefType brieftype);

        List<Clipping> GetByFuzzySearch(string search, AppEntities.SearchType type);

        List<Clipping> GetByContent(string content);

        List<Clipping> GetAll();

        List<Clipping> GetByBookName(string bookname);
        
        List<string> GetBookNamesList();

        int GetCount();

        bool Add(Clipping clipping);

        int Add(List<Clipping> listClippings);

        bool Update(Clipping clipping);

        bool UpdateBriefTypeByKey(Clipping clipping);

        bool Delete(string key);

        int Delete(List<Clipping> listClippings);
        
        bool DeleteAll();
    }
}
