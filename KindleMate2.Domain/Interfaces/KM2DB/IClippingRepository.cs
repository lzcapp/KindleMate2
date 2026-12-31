using KindleMate2.Domain.Entities.KM2DB;
using KindleMate2.Shared.Entities;

namespace KindleMate2.Domain.Interfaces.KM2DB {
    public interface IClippingRepository {
        List<BookNameMapping> GetBookNameMappings(bool allowMissingTable = false);

        /// <summary>补充来源映射；相同来源键的目标库记录优先，不覆盖已有整理结果。</summary>
        void ImportBookNameMappings(IEnumerable<BookNameMapping> mappings);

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
